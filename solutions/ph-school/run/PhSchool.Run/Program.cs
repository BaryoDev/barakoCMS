using barakoCMS.Data;
using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Logging;
using barakoCMS.Infrastructure.Security;
using Microsoft.Extensions.Configuration.Json;
using PhSchool.Run;
using Serilog;

// Read by Npgsql when it starts, so it is set before anything else runs.
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

try
{
    AddSchoolSettings(builder);
    builder.Configuration.AddSecretFilesFromEnvironment();

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .MaskRequestCredentials()
        .WriteTo.Console());

    builder.Services.AddBarakoCMS(builder.Configuration);
    builder.Services.AddHostedService<SampleSchools>();

    var app = builder.Build();
    KeepNoCopyOfRecords(app);
    var screens = new StaffScreens(Path.Combine(AppContext.BaseDirectory, "office"));
    screens.ServeFiles(app);
    app.UseBarakoCMS();
    screens.ServePage(app);
    // The first word names a command, such as db-migrate, and a dash a setting. A command looks at the database as it is.
    if (args.Length > 0 && !args[0].StartsWith('-'))
    {
        return await app.RunBarakoCommandsAsync(args);
    }

    await app.ApplyMartenSchemaAsync();
    await DataSeeder.SeedAsync(app);
    await app.RunBarakoModuleSeedersAsync();
    await app.RunAsync();
    return 0;
}
catch (Exception e)
{
    // An unhandled exception in a container's first process can leave it spinning instead of stopped.
    Console.Error.WriteLine(e);
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

// Over core's own settings file, which is published next to this one, and under the environment.
static void AddSchoolSettings(WebApplicationBuilder builder)
{
    var sources = builder.Configuration.Sources;
    var after = sources.ToList().FindLastIndex(s => s is JsonConfigurationSource) + 1;
    var settings = new JsonConfigurationSource { Path = "school.json", FileProvider = builder.Environment.ContentRootFileProvider };
    sources.Insert(after, settings);
}

// Added first, so it also reaches the answers core writes itself. An endpoint's own header stays. The module does it for its own routes.
static void KeepNoCopyOfRecords(WebApplication app) => app.Use((context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/contents"))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.TryAdd("Cache-Control", "no-store");
            return Task.CompletedTask;
        });
    }

    return next();
});
