using System.Diagnostics;
using System.Text.Json;
using CookEase.Infrastructure.ImageRecognition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace CookEase.Infrastructure.Tests;

public sealed class ImageRecognitionComparisonTests(ITestOutputHelper output)
{
    [LiveImageRecognitionFact]
    [Trait("Category", "LiveImageRecognition")]
    public async Task Compare_configured_models_on_the_same_labelled_images()
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables()
            .Build();
        var candidates = configuration.GetSection("ImageRecognitionComparison:Candidates")
            .Get<ImageRecognitionOptions[]>() ?? [];
        Assert.NotEmpty(candidates);
        Assert.All(candidates, candidate =>
        {
            Assert.Contains(candidate.Provider, new[] { "Gemini", "OpenAI" });
            Assert.False(string.IsNullOrWhiteSpace(candidate.Model), "Each candidate needs a model ID.");
            Assert.False(string.IsNullOrWhiteSpace(candidate.ApiKey), "Each candidate needs its own provider API key.");
        });

        var manifestPath = Environment.GetEnvironmentVariable("COOKEASE_VISION_CASES");
        Assert.False(string.IsNullOrWhiteSpace(manifestPath), "Set COOKEASE_VISION_CASES to your labelled image manifest.");
        var manifestDirectory = Path.GetDirectoryName(Path.GetFullPath(manifestPath!))!;
        var cases = JsonSerializer.Deserialize<ImageCase[]>(await File.ReadAllTextAsync(manifestPath!),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.NotEmpty(cases);

        // Validate every fixture before making any paid requests. Labels never enter the prompt.
        foreach (var sample in cases)
        {
            Assert.False(string.IsNullOrWhiteSpace(sample.ImagePath));
            Assert.NotNull(sample.ExpectedItemNames);
            Assert.All(sample.ExpectedItemNames, name => Assert.False(string.IsNullOrWhiteSpace(name)));
            var path = Path.Combine(manifestDirectory, sample.ImagePath);
            Assert.True(File.Exists(path), $"Missing image: {sample.ImagePath}");
            Assert.InRange(new FileInfo(path).Length, 1L, ImageRecognitionClient.MaxImageBytes);
            _ = MediaType(path);
        }

        var results = new List<object>();
        var failures = 0;
        using var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 1024 * 1024
        };
        foreach (var candidate in candidates)
        {
            var client = new ImageRecognitionClient(http, Options.Create(candidate));
            foreach (var sample in cases)
            {
                var path = Path.Combine(manifestDirectory, sample.ImagePath);
                var image = await File.ReadAllBytesAsync(path);
                var watch = Stopwatch.StartNew();
                try
                {
                    var json = await client.RecognizeAsync(image, MediaType(path));
                    watch.Stop();
                    var actual = json.GetProperty("items").EnumerateArray()
                        .Select(item => item.GetProperty("itemName").GetString()!).ToArray();
                    var (precision, recall, f1) = Score(sample.ExpectedItemNames, actual);
                    results.Add(new
                    {
                        candidate.Provider, candidate.Model, sample.ImagePath,
                        elapsedMilliseconds = watch.ElapsedMilliseconds, precision, recall, f1, result = json
                    });
                    output.WriteLine($"{candidate.Provider}/{candidate.Model} | {sample.ImagePath} | " +
                        $"{watch.ElapsedMilliseconds} ms | precision {precision:F2} | recall {recall:F2} | F1 {f1:F2}");
                }
                catch (Exception error) when (error is HttpRequestException or InvalidDataException or OperationCanceledException)
                {
                    failures++;
                    // Record categories/status only; provider errors may contain private data.
                    results.Add(new
                    {
                        candidate.Provider, candidate.Model, sample.ImagePath,
                        elapsedMilliseconds = watch.ElapsedMilliseconds,
                        error = error.GetType().Name,
                        httpStatus = (error as HttpRequestException)?.StatusCode
                    });
                    output.WriteLine($"{candidate.Provider}/{candidate.Model} | {sample.ImagePath} | failed: {error.GetType().Name}");
                }
            }
        }

        var resultsDirectory = Path.Combine(AppContext.BaseDirectory, "TestResults");
        Directory.CreateDirectory(resultsDirectory);
        var resultsPath = Path.Combine(resultsDirectory, $"vision-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.json");
        await File.WriteAllTextAsync(resultsPath, JsonSerializer.Serialize(results,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        output.WriteLine($"Full JSON results: {resultsPath}");
        Assert.True(failures == 0, $"{failures} provider calls failed. See the comparison report.");
    }

    [Fact]
    public void Scoring_counts_missing_and_invented_foods_and_handles_empty_images()
    {
        Assert.Equal((0.5, 0.5, 0.5), Score(["Milk", "Eggs"], [" milk ", "Apple"]));
        Assert.Equal((1.0, 1.0, 1.0), Score([], []));
        Assert.Equal(0.0, Score(["Milk"], []).F1);
        Assert.Equal(0.0, Score([], ["Milk"]).F1);
    }

    private static (double Precision, double Recall, double F1) Score(string[] expected, string[] actual)
    {
        var expectedNames = expected.Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actualNames = actual.Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = expectedNames.Intersect(actualNames, StringComparer.OrdinalIgnoreCase).Count();
        var precision = actualNames.Count == 0 ? (expectedNames.Count == 0 ? 1.0 : 0.0) : (double)matches / actualNames.Count;
        var recall = expectedNames.Count == 0 ? 1.0 : (double)matches / expectedNames.Count;
        var f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
        return (precision, recall, f1);
    }

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        _ => throw new InvalidDataException("Comparison images must be JPEG or PNG.")
    };

    public sealed record ImageCase(string ImagePath, string[] ExpectedItemNames);
}

public sealed class LiveImageRecognitionFactAttribute : FactAttribute
{
    public LiveImageRecognitionFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("COOKEASE_RUN_LIVE_VISION_TESTS") != "1")
            Skip = "Paid external API comparison: set COOKEASE_RUN_LIVE_VISION_TESTS=1 to opt in.";
    }
}
