using System.Text.Json;

namespace CookEase.Application.ImageRecognition;

public interface IImageRecognitionClient
{
    Task<JsonElement> RecognizeAsync(
        byte[] image,
        string mediaType,
        CancellationToken cancellationToken = default);
}
