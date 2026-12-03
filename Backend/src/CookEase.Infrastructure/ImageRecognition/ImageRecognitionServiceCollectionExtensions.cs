using CookEase.Application.ImageRecognition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CookEase.Infrastructure.ImageRecognition;

public static class ImageRecognitionServiceCollectionExtensions
{
    public static IServiceCollection AddImageRecognition(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ImageRecognitionOptions>(configuration.GetSection("ImageRecognition"));
        services.AddHttpClient<IImageRecognitionClient, ImageRecognitionClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(90);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        });
        return services;
    }
}
