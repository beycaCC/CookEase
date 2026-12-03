using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CookEase.Application.ImageRecognition;
using CookEase.Infrastructure.ImageRecognition;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace CookEase.Infrastructure.Tests;

public sealed class ImageRecognitionEndpointTests(ITestOutputHelper output)
{
    private const string Route = "/api/imageRecognition";
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a9WQAAAAASUVORK5CYII=");

    [Fact]
    public async Task Multipart_upload_reaches_provider_and_returns_food_json_without_saving_inventory()
    {
        using var handler = new ProviderHandler();
        await using var baseFactory = new FridgeApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.Configure<ImageRecognitionOptions>(ConfigureOfflineOptions);
            services.AddHttpClient<IImageRecognitionClient, ImageRecognitionClient>()
                .ConfigurePrimaryHttpMessageHandler(() => handler);
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        using var form = Upload(Png, "image/png");
        using var response = await client.PostAsync(Route, form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Milk", result.RootElement.GetProperty("items")[0].GetProperty("itemName").GetString());
        Assert.Equal(1, handler.Calls);
        using var inventory = await client.GetAsync("/api/fridgeItems");
        Assert.Equal("[]", await inventory.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("missing", 400)]
    [InlineData("empty", 400)]
    [InlineData("wrongType", 415)]
    [InlineData("wrongBytes", 400)]
    [InlineData("oversized", 413)]
    [InlineData("anonymous", 401)]
    public async Task Invalid_or_unauthenticated_uploads_do_not_call_provider(string scenario, int expectedStatus)
    {
        using var handler = new ProviderHandler();
        await using var baseFactory = new FridgeApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.Configure<ImageRecognitionOptions>(ConfigureOfflineOptions);
            services.AddHttpClient<IImageRecognitionClient, ImageRecognitionClient>()
                .ConfigurePrimaryHttpMessageHandler(() => handler);
        }));
        using var client = factory.CreateClient();
        if (scenario != "anonymous")
            client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        var bytes = scenario switch
        {
            "empty" => [],
            "wrongBytes" => Encoding.UTF8.GetBytes("not an image"),
            "oversized" => new byte[ImageRecognitionClient.MaxImageBytes + 1],
            _ => Png
        };
        using var form = Upload(bytes, scenario == "wrongType" ? "image/heic" : "image/png",
            scenario == "missing" ? "wrongField" : "image");
        using var response = await client.PostAsync(Route, form);
        Assert.Equal(expectedStatus, (int)response.StatusCode);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("configuration", 503)]
    [InlineData("http", 502)]
    [InlineData("invalidJson", 502)]
    [InlineData("timeout", 504)]
    public async Task Provider_failures_return_useful_status_without_private_details(string failure, int status)
    {
        await using var baseFactory = new FridgeApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IImageRecognitionClient>(new FailingClient(failure))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        using var form = Upload(Png, "image/png");
        using var response = await client.PostAsync(Route, form);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.DoesNotContain("private-provider-data", await response.Content.ReadAsStringAsync());
    }

    [LiveImageRecognitionFact]
    [Trait("Category", "LiveImageRecognitionEndpoint")]
    public async Task Real_photos_are_uploaded_to_the_endpoint_and_responses_are_saved_for_review()
    {
        var directory = Environment.GetEnvironmentVariable("COOKEASE_VISION_IMAGES");
        if (!string.IsNullOrWhiteSpace(directory))
            directory = Path.GetFullPath(directory, AppContext.BaseDirectory);
        Assert.True(Directory.Exists(directory), "Set COOKEASE_VISION_IMAGES to a folder containing real JPEG/PNG photos.");
        var files = Directory.GetFiles(directory!).Where(path =>
            Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png").Order().ToArray();
        Assert.NotEmpty(files);
        var configuration = new ConfigurationBuilder().AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables().Build();
        var settings = configuration.GetSection("ImageRecognition").Get<ImageRecognitionOptions>()!;
        Assert.NotNull(settings);
        Assert.False(string.IsNullOrWhiteSpace(settings.Model), "Configure ImageRecognition:Model in API User Secrets.");
        Assert.False(string.IsNullOrWhiteSpace(settings.ApiKey), "Configure ImageRecognition:ApiKey in API User Secrets.");

        await using var baseFactory = new FridgeApiFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.Configure<ImageRecognitionOptions>(options =>
            {
                options.Provider = settings.Provider;
                options.Model = settings.Model;
                options.ApiKey = settings.ApiKey;
            })));
        using var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(120);
        // Authentication exists only in the test host; the production endpoint still requires a real login.
        client.DefaultRequestHeaders.Add("X-Test-User", Guid.NewGuid().ToString());
        var resultsDirectory = Path.Combine(directory!, "results", $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(resultsDirectory);
        var failures = new List<string>();
        foreach (var path in files)
        {
            var mediaType = Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            using var form = new MultipartFormDataContent();
            using var image = new StreamContent(File.OpenRead(path));
            image.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            form.Add(image, "image", Path.GetFileName(path));
            using var response = await client.PostAsync(Route, form);
            var json = await response.Content.ReadAsStringAsync();
            var resultPath = Path.Combine(resultsDirectory, Path.GetFileName(path) + ".json");
            await File.WriteAllTextAsync(resultPath, json);
            output.WriteLine($"{Path.GetFileName(path)} -> {(int)response.StatusCode}: {resultPath}");
            output.WriteLine(json);
            if (response.StatusCode != HttpStatusCode.OK)
                failures.Add($"{Path.GetFileName(path)}: {(int)response.StatusCode}");
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static MultipartFormDataContent Upload(byte[] bytes, string mediaType, string field = "image")
    {
        var form = new MultipartFormDataContent();
        var image = new ByteArrayContent(bytes);
        image.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(image, field, "photo.png");
        return form;
    }

    private static void ConfigureOfflineOptions(ImageRecognitionOptions options)
    {
        options.Provider = "Gemini";
        options.Model = "test-model";
        options.ApiKey = "test-key";
    }

    private sealed class ProviderHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal($"data:image/png;base64,{Convert.ToBase64String(Png)}",
                body.RootElement.GetProperty("messages")[1].GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
            var food = """{"items":[{"itemName":"Milk","amount":null,"unit":null,"expirationDate":null,"notes":""}],"warnings":[]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { finish_reason = "stop", message = new { content = food } } }
                }), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FailingClient(string failure) : IImageRecognitionClient
    {
        public Task<JsonElement> RecognizeAsync(byte[] image, string mediaType, CancellationToken cancellationToken = default) =>
            throw (failure switch
            {
                "configuration" => new InvalidOperationException("private-provider-data"),
                "http" => new HttpRequestException("private-provider-data"),
                "invalidJson" => new InvalidDataException("private-provider-data"),
                _ => new TaskCanceledException("private-provider-data")
            });
    }
}
