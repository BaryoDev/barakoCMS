using System.Runtime.CompilerServices;

namespace BarakoCMS.Tests;

/// <summary>
/// Turns on Npgsql's legacy timestamp behaviour before any test runs, as Program.cs does for a host.
/// </summary>
/// <remarks>
/// Npgsql reads the switch once, the first time anything in the process touches its type mapping. A
/// test that opened a connection before the first host was built fixed it off for the whole run, and
/// every later host then failed to write a UTC DateTime to a timestamp column, so
/// SwitchTenantRequestTests answered 500 or passed depending on which class ran first.
/// </remarks>
internal static class NpgsqlLegacyTimestamps
{
    [ModuleInitializer]
    internal static void TurnOn() => AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
}
