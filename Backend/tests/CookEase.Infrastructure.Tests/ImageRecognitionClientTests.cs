using System.Net;
using System.Text;
using System.Text.Json;
using CookEase.Application.ImageRecognition;
using CookEase.Infrastructure.ImageRecognition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace CookEase.Infrastructure.Tests;

public sealed class ImageRecognitionClientTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a9WQAAAAASUVORK5CYII=");
    private const string FoodJson = """
        {"items":[{"itemName":"Milk","amount":null,"unit":null,"expirationDate":null,"notes":"Label unreadable."}],"warnings":[]}
        """;

    [Theory]
    [InlineData("Gemini", "generativelanguage.googleapis.com", "/v1beta/openai/chat/completions")]
    [InlineData("OpenAI", "api.openai.com", "/v1/chat/completions")]
    public async Task Sends_image_and_schema_to_selected_provider_and_returns_only_food_json(
        string provider, string host, string path)
    {
        using var handler = new StubHandler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(host, request.RequestUri!.Host);
            Assert.Equal(path, request.RequestUri.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-key", request.Headers.Authorization.Parameter);
            Assert.Empty(request.RequestUri.Query);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
            Assert.Equal($"data:image/png;base64,{Convert.ToBase64String(Png)}",
                body.RootElement.GetProperty("messages")[1].GetProperty("content")[1]
                    .GetProperty("image_url").GetProperty("url").GetString());
            Assert.True(body.RootElement.GetProperty("response_format")
                .GetProperty("json_schema").GetProperty("strict").GetBoolean());
            return Completion(FoodJson);
        });
        using var http = new HttpClient(handler);
        var result = await NewClient(http, provider).RecognizeAsync(Png, "image/png");
        Assert.Equal("Milk", result.GetProperty("items")[0].GetProperty("itemName").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("items")[0].GetProperty("expirationDate").ValueKind);
        Assert.False(result.TryGetProperty("choices", out _));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{}")]
    [InlineData("{\"items\":[],\"warnings\":null}")]
    [InlineData("{\"items\":[{\"itemName\":\"Milk\",\"amount\":-1,\"unit\":\"Liter\",\"expirationDate\":null,\"notes\":\"\"}],\"warnings\":[]}")]
    [InlineData("{\"items\":[{\"itemName\":\"Milk\",\"amount\":1,\"unit\":null,\"expirationDate\":null,\"notes\":\"\"}],\"warnings\":[]}")]
    [InlineData("{\"items\":[{\"itemName\":\"Milk\",\"amount\":null,\"unit\":null,\"expirationDate\":\"2026-02-30\",\"notes\":\"\"}],\"warnings\":[]}")]
    public async Task Rejects_malformed_or_invalid_food_json(string output)
    {
        using var http = new HttpClient(new StubHandler(_ => Task.FromResult(Completion(output))));
        await Assert.ThrowsAsync<InvalidDataException>(() => NewClient(http).RecognizeAsync(Png, "image/png"));
    }

    [Theory]
    [InlineData("length", null)]
    [InlineData("content_filter", null)]
    [InlineData("stop", "refused")]
    public async Task Rejects_incomplete_or_refused_output_even_when_content_is_valid(string finishReason, string? refusal)
    {
        using var http = new HttpClient(new StubHandler(_ =>
            Task.FromResult(Completion(FoodJson, finishReason, refusal))));
        await Assert.ThrowsAsync<InvalidDataException>(() => NewClient(http).RecognizeAsync(Png, "image/png"));
    }

    [Fact]
    public async Task Reports_http_status_without_leaking_provider_body_or_retrying()
    {
        using var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("private receipt text and test-key")
        }));
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => NewClient(http).RecognizeAsync(Png, "image/png"));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.DoesNotContain("private", error.ToString());
        Assert.DoesNotContain("test-key", error.ToString());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Rejects_bad_inputs_and_missing_settings_before_any_http_request()
    {
        using var handler = new StubHandler(_ => throw new Exception("Must not send a request."));
        using var http = new HttpClient(handler);
        var client = NewClient(http);
        await Assert.ThrowsAsync<ArgumentException>(() => client.RecognizeAsync([], "image/png"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RecognizeAsync(new byte[ImageRecognitionClient.MaxImageBytes + 1], "image/png"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RecognizeAsync(Png, "image/jpeg"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RecognizeAsync(Png, "image/heic"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewClient(http, "Unknown").RecognizeAsync(Png, "image/png"));
        var unconfigured = new ImageRecognitionClient(http, Options.Create(new ImageRecognitionOptions()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => unconfigured.RecognizeAsync(Png, "image/png"));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Honours_cancellation()
    {
        using var http = new HttpClient(new StubHandler(_ => Task.FromResult(Completion(FoodJson))));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewClient(http).RecognizeAsync(Png, "image/png", cancellation.Token));
    }

    [Fact]
    public void Registration_does_not_require_a_key_to_start_unrelated_features()
    {
        var services = new ServiceCollection();
        services.AddImageRecognition(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        Assert.IsType<ImageRecognitionClient>(provider.GetRequiredService<IImageRecognitionClient>());
    }

    private static ImageRecognitionClient NewClient(HttpClient http, string provider = "Gemini") =>
        new(http, Options.Create(new ImageRecognitionOptions
        {
            Provider = provider, Model = "test-model", ApiKey = "test-key"
        }));

    private static HttpResponseMessage Completion(string json, string finishReason = "stop", string? refusal = null) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = finishReason, message = new { content = json, refusal } } }
            }), Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return respond(request);
        }
    }
}
