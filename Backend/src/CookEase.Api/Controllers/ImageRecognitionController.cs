using CookEase.Application.ImageRecognition;
using CookEase.Infrastructure.ImageRecognition;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CookEase.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/imageRecognition")]
public class ImageRecognitionController(IImageRecognitionClient imageRecognitionClient) : ControllerBase
{
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ImageRecognitionClient.MaxImageBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = ImageRecognitionClient.MaxImageBytes + 1024 * 1024)]
    public async Task<IActionResult> RecognizeImage([FromForm] IFormFile? image, CancellationToken cancellationToken)
    {
        if (image is null || image.Length == 0)
            return Problem(statusCode: 400, title: "Upload a JPEG or PNG using the 'image' form field.");
        if (image.Length > ImageRecognitionClient.MaxImageBytes)
            return Problem(statusCode: 413, title: "The image must be no larger than 10 MiB.");
        if (image.ContentType is not ("image/jpeg" or "image/png"))
            return Problem(statusCode: 415, title: "Only JPEG and PNG images are supported.");

        using var buffer = new MemoryStream((int)image.Length);
        await image.CopyToAsync(buffer, cancellationToken);
        try
        {
            var result = await imageRecognitionClient.RecognizeAsync(
                buffer.ToArray(), image.ContentType, cancellationToken);
            return Ok(result);
        }
        catch (ArgumentException)
        {
            return Problem(statusCode: 400, title: "The image bytes must match the JPEG or PNG media type.");
        }
        catch (InvalidOperationException)
        {
            return Problem(statusCode: 503, title: "Image recognition is not configured.",
                detail: "Configure ImageRecognition:Provider, Model, and ApiKey on the server.");
        }
        catch (HttpRequestException)
        {
            return Problem(statusCode: 502, title: "The image recognition provider request failed.");
        }
        catch (InvalidDataException)
        {
            return Problem(statusCode: 502, title: "The provider did not return a complete, valid food result.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Problem(statusCode: 504, title: "The image recognition provider timed out.");
        }
    }
}
