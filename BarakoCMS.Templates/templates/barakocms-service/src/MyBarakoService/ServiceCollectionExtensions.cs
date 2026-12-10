using Microsoft.Extensions.Options;

namespace MyBarakoService;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// <see cref="ServiceOptions"/> bound from configuration and checked when the host starts, so a
    /// missing secret or tenant stops the service before it answers anything.
    /// </summary>
    public static IServiceCollection AddServiceOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ServiceOptions>()
            .Bind(configuration.GetSection(ServiceOptions.Section))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Secret), "BarakoService:Secret is not set. Set it to the secret the Publish step signs with.")
            .Validate(o => Uri.TryCreate(o.BarakoUrl, UriKind.Absolute, out _), "BarakoService:BarakoUrl is not set to an absolute URL.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Tenant), "BarakoService:Tenant is not set. Set it to the tenant this service answers for, or default for a site with one tenant.")
            .Validate(o => o.ToleranceSeconds > 0, "BarakoService:ToleranceSeconds must be above zero.")
            .Validate(o => o.MaxBodyBytes > 0, "BarakoService:MaxBodyBytes must be above zero.")
            .Validate(o => o.MaxRememberedMessages > 0, "BarakoService:MaxRememberedMessages must be above zero.")
            .Validate(o => o.WriteTimeoutSeconds > 0, "BarakoService:WriteTimeoutSeconds must be above zero.")
            .ValidateOnStart();

        return services;
    }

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
