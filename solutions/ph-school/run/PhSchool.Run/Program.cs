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

    Log.Logger = new LoggerConfiguration()
        .ReadFrom.Configuration(builder.Configuration)
        .Enrich.FromLogContext()
        .MaskRequestCredentials()
        .WriteTo.Console()
        .CreateLogger();
    builder.Host.UseSerilog();

    builder.Services.AddHttpClient();
    builder.Services.AddBarakoCMS(builder.Configuration);
    builder.Services.AddHostedService<SampleSchools>();

    var app = builder.Build();
    app.UseBarakoCMS();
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
