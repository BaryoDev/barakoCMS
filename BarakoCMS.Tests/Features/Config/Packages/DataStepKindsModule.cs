using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>What the test module's kind did and can be told to do, so a test can make it fail inside the upgrade's transaction.</summary>
internal sealed class DataStepKindsProbe
{
    /// <summary>A value an exception carries, which must not reach an answer, the audit log or the host's log.</summary>
    public const string Secret = "secret-token-4b7e19c2";

    /// <summary>While set, the kind throws for every entry it is asked about.</summary>
    public volatile bool Throw;
}

/// <summary>
/// A module in the test project that adds one data step kind, <c>Kits.digits</c>: it keeps the digits of a text field, at
/// most <c>with.max</c> of them. It goes through the same registry a module goes through at startup.
/// </summary>
internal sealed class DataStepKindsModule(DataStepKindsProbe probe) : IBarakoModule
{
    public const string Digits = "Kits.digits";

    public string Name => "Kits";

    public void ConfigureDataSteps(IModuleDataSteps steps) => steps.AddKind(Digits, new DigitsKind(probe));

    /// <summary>Adds this module's kind to a derived test host's one set of kinds, through the registry and its naming rules.</summary>
    public void AddTo(IServiceCollection services)
    {
        var kinds = (ModuleDataStepKinds)services.Single(d => d.ServiceType == typeof(ModuleDataStepKinds)).ImplementationInstance!;
        ConfigureDataSteps(new ModuleDataStepRegistry(kinds).For(this));
    }

    private sealed class DigitsKind(DataStepKindsProbe probe) : IDataStepKind
    {
        public IReadOnlyList<string> Validate(IReadOnlyList<string> fields, JsonElement with) =>
            with.TryGetProperty("max", out var max) && !(max.ValueKind == JsonValueKind.Number && max.TryGetInt32(out var count) && count is >= 1 and <= 20)
                ? ["max is a number from 1 to 20."]
                : [];

        public IReadOnlyDictionary<string, object>? Rewrite(IReadOnlyDictionary<string, object> entry, IReadOnlyList<string> fields, JsonElement with)
        {
            if (probe.Throw)
            {
                throw new InvalidOperationException(DataStepKindsProbe.Secret);
            }

            var max = with.TryGetProperty("max", out var limit) && limit.TryGetInt32(out var count) ? count : int.MaxValue;
            var answer = new Dictionary<string, object>();
            foreach (var field in fields)
            {
                var key = entry.Keys.FirstOrDefault(k => string.Equals(k, field, StringComparison.OrdinalIgnoreCase));
                var text = key is null ? null : entry[key] switch
                {
                    string s => s,
                    JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                    _ => null,
                };
                if (text is null)
                {
                    continue;
                }

                var digits = new string([.. text.Where(char.IsAsciiDigit).Take(max)]);
                if (digits != text)
                {
                    answer[field] = digits;
                }
            }

            return answer.Count == 0 ? null : answer;
        }
    }
}
