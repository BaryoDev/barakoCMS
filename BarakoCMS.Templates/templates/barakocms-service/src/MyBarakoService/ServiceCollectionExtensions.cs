using Microsoft.Extensions.Options;

namespace MyBarakoService;

public static class ServiceCollectionExtensions
{
    /// <summary>The client the write back uses, built from <see cref="ServiceOptions"/>.</summary>
    public static IServiceCollection AddBarakoWriteBack(this IServiceCollection services)
    {
        services.AddHttpClient<IResultWriter, BarakoResultWriter>((sp, http) =>
            {
                var o = sp.GetRequiredService<IOptions<ServiceOptions>>().Value;
                http.BaseAddress = new Uri(o.BarakoUrl!);
                http.Timeout = TimeSpan.FromSeconds(o.WriteTimeoutSeconds);
            })
            // The write goes to BarakoUrl and nowhere else. A redirect is a failed write: following it
            // would send the API key and the body to whatever the answer names.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        return services;
    }
}
