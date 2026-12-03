namespace CookEase.Infrastructure.ImageRecognition;

public sealed class ImageRecognitionOptions
{
    public string Provider { get; set; } = "Gemini";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";
}
