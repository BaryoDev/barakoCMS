using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Health;
using barakoCMS.Infrastructure.Logging;
using barakoCMS.Infrastructure.Security;
using JasperFx;
using Serilog;
using Serilog.Events;
using Prometheus;

// `--health-probe [path]` is the container healthcheck: the runtime image has no shell or curl to
// run one. It answers before anything below is built, so it never opens the database, runs the
// seeder or applies a migration, and a probe every few seconds stays cheap.
if (HealthProbe.IsProbe(args))
{
    Environment.Exit(await HealthProbe.RunAsync(args, Environment.GetEnvironmentVariable, Console.Out));
}

// The codebase stores UTC DateTime values throughout. Npgsql 6+ refuses to bind a Kind=UTC
// DateTime to a 'timestamp without time zone' column, which made every LINQ query that compares
// a DateTime field to DateTime.UtcNow throw — silently breaking token-revocation checks. This
// switch (set before Npgsql initializes) restores the DateTime<->timestamp mapping the code assumes.
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

// Secrets handed over as files (Docker or Kubernetes secrets) join configuration after every other
// source. A file that cannot be read stops the host here, before anything is built from it.
try
{
    builder.Configuration.AddSecretFilesFromEnvironment();
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    Environment.Exit(1);
}

// 1. Configure Serilog
//
// The static logger is one object for the whole process. A real process owns it: the bootstrap
// logger below carries startup failures to the console until the host's own logger replaces it, and
// the host closes it on the way out. A host built inside a test process shares the process with
// other hosts, so Serilog:PreserveStaticLogger set to true leaves the static logger alone: no
// bootstrap logger, the host logs through its own, and nothing is closed when it stops. Unset, blank
// or anything but true is a real process.
var preserveStaticLogger = bool.TryParse(builder.Configuration["Serilog:PreserveStaticLogger"], out var preserve) && preserve;

if (!preserveStaticLogger)
{
    Log.Logger = new LoggerConfiguration()
        .ReadFrom.Configuration(builder.Configuration)
        .Enrich.FromLogContext()
        .MaskRequestCredentials()
        .WriteTo.Console()
        .CreateLogger();
}

builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .MaskRequestCredentials()
        .WriteTo.Console();

    if (context.Configuration.GetValue<bool>("Serilog:WriteToFile"))
    {
        configuration.WriteTo.File("logs/log-.txt", rollingInterval: RollingInterval.Day);
    }
}, preserveStaticLogger: preserveStaticLogger);

// Registration and pipeline setup are inside the try, not ahead of it. AddBarakoCMS is where a
// missing connection string or JWT key throws, and an exception left to the runtime ends in
// abort(). In a container this process is PID 1, which the kernel does not kill with a signal it
// has no handler for, so the host logged the error and spun instead of exiting (#763).
try
{
    builder.Services.AddBarakoCMS(builder.Configuration);

    var app = builder.Build();

    app.UseBarakoCMS();

    // NOTE: /health, /health/live and /health/ready are mapped inside UseBarakoCMS (see
    // ServiceCollectionExtensions), each with a minimal response writer so they don't leak internal
    // check details to anonymous callers.

    // UseHttpMetrics is inside UseBarakoCMS, ahead of the endpoints that answer requests.
    app.MapMetrics("/metrics", app.Services.GetRequiredService<barakoCMS.Infrastructure.Observability.HostMetrics>().Registry);

    Log.Information("Starting BarakoCMS Host...");

    // A bare first argument names a command: db-migrate, or JasperFx's db-assert, db-patch, db-apply and help. A
    // leading dash is a .NET or ASP.NET flag such as --urls, which JasperFx detects and hands
    // straight back to the normal host, so those still serve and still need the schema work
    // below. Deciding this on args.Length alone left a --urls host with whatever tables its first
    // request happened to create.
    var willServe = args.Length == 0 || args[0].StartsWith('-') || args[0] == "run";

    if (willServe)
    {
        // Create the schema up front, before anything reads it. Production runs
        // AutoCreate.CreateOnly, which creates missing objects but never alters an existing one, so
        // a fresh database works and an upgrade needing an ALTER fails here loudly. That is
        // deliberate: the ALTER goes through `db-patch` as a reviewed SQL file applied before the
        // deploy. See docs/upgrading-to-4.0.md.
        await app.ApplyMartenSchemaAsync();
    }

    // The seed stays in the background so the process can answer probes while it runs, but
    // readiness is held closed until the roles and users are stored. Before this, the host was ready
    // the moment Kestrel bound and then slept five seconds before seeding, so every request in that
    // window saw no roles and no admin: sign-in failed, and a registration was stored with an empty
    // RoleIds.
    // /health and /health/live keep answering throughout, so a slow seed cannot get the pod killed.
    // The search text fill that follows does not hold readiness: on a large site it is slow, and a
    // failure of it would keep a working site out of rotation. See issue #256.
    if (willServe && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SKIP_SEEDER")))
    {
        var seedGate = app.Services.GetRequiredService<barakoCMS.Infrastructure.Health.StartupSeedGate>();
        seedGate.MarkPending();

        _ = Task.Run(async () =>
        {
            try
            {
                Log.Information("[Background] Starting Data Seeder...");
                await barakoCMS.Data.DataSeeder.SeedBeforeServingAsync(app);
                seedGate.MarkCompleted();
                Log.Information("[Background] Roles and users seeded.");
            }
            catch (Exception ex)
            {
                seedGate.MarkFailed(ex);
                Log.Error(ex, "[Background] Data Seeder Failed!");
            }
        });
    }

    Log.Information("BarakoCMS App Running...");

    // Dispatches a db-* command when one was named, and runs the host exactly as app.Run() did
    // otherwise. A failed command comes back as a return value rather than an exception, so it has
    // to reach the exit code the same way the catch below does.
    Environment.ExitCode = await app.RunBarakoCommandsAsync(args);
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    // Everything that decides whether a deploy worked reads the exit code: CI, docker run wrappers,
    // systemd, a k8s Job container. Ending normally after a fatal error reports the broken deploy
    // as a success.
    Environment.ExitCode = 1;
}
finally
{
    Log.Information("BarakoCMS Host Shutting Down...");
    if (!preserveStaticLogger)
    {
        Log.CloseAndFlush();
    }
}
// Stays public. WebApplicationFactory<Program> is the test host's entry point, and a public test
// class cannot implement IClassFixture over an internal one, so internalising this would make forty
// test classes internal to buy nothing: the type is an empty partial with no members for section 6
// to freeze.
public partial class Program { }
