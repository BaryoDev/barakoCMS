using System.Reflection;
using Serilog;

namespace barakoCMS.Modules;

/// <summary>
/// Decides which modules the host refuses for the module contract they were built against, and
/// what it says to each.
/// </summary>
/// <remarks>
/// A module states its contract version in <see cref="IBarakoModule.ContractVersion"/>, and one that
/// states nothing is accepted. A module built before contract version 2 that states nothing and
/// overrides a removed member would load and then never have that member called, so its schema and
/// seeds would vanish without a line in the log. The assembly a module ships in says what it was
/// built against, whether or not the module says so, so that is read as well.
/// </remarks>
internal static class ModuleContractCheck
{
    /// <summary>
    /// The first <c>BarakoCMS.Abstractions</c> assembly version that implements the current
    /// <see cref="ModuleContract.MinimumSupported"/>. Moves with it.
    /// </summary>
    public static readonly Version MinimumAbstractions = new(6, 0, 0, 0);

    /// <summary>Where a module author finds what replaces each removed member.</summary>
    public const string UpgradeGuide = "https://github.com/BaryoDev/barakoCMS/blob/master/docs/upgrading-to-6.0.md";

    private const string AbstractionsName = "BarakoCMS.Abstractions";

    /// <summary>
    /// Throws for the modules this core cannot honour, and otherwise logs the one line naming the
    /// modules that state no version.
    /// </summary>
    public static void Enforce(IReadOnlyList<IBarakoModule> modules)
    {
        if (Refusal(modules) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        if (UnstatedLine(modules) is { } unstated)
        {
            Log.Information("{Message}", unstated);
        }
    }

    /// <summary>
    /// The refusal for the modules this core cannot honour, or null when there are none. Advice is
    /// given per module: one built against an older contract is told to rebuild, and one that asks
    /// for a newer contract than this core implements is told to update or to run a newer core.
    /// </summary>
    /// <param name="modules">The enabled modules.</param>
    /// <param name="referencesOf">
    /// The assemblies a module's own assembly references. Defaults to reading them from the
    /// assembly; a test passes its own, since a module built against an old package cannot be
    /// built from the current source.
    /// </param>
    public static string? Refusal(
        IReadOnlyList<IBarakoModule> modules, Func<Type, IEnumerable<AssemblyName>>? referencesOf = null)
    {
        referencesOf ??= type => type.Assembly.GetReferencedAssemblies();
        var tooOld = new List<(string Name, string Entry)>();
        var tooNew = new List<(string Name, string Entry)>();

        foreach (var module in modules)
        {
            var declared = module.ContractVersion;
            if (declared == 0)
            {
                if (OlderContractReason(module.GetType(), referencesOf(module.GetType())) is { } reason)
                {
                    tooOld.Add((module.Name, $"{module.Name} ({reason})"));
                }
            }
            else if (declared < ModuleContract.MinimumSupported)
            {
                tooOld.Add((module.Name, $"{module.Name} (declares contract v{declared})"));
            }
            else if (declared > ModuleContract.Version)
            {
                tooNew.Add((module.Name, $"{module.Name} (declares contract v{declared})"));
            }
        }

        if (tooOld.Count == 0 && tooNew.Count == 0)
        {
            return null;
        }

        var message = $"This barakoCMS implements module contract v{ModuleContract.Version} and supports "
                      + $"v{ModuleContract.MinimumSupported} through v{ModuleContract.Version}. Refusing to load: "
                      + string.Join(", ", tooOld.Concat(tooNew).Select(m => m.Entry));

        if (tooOld.Count > 0)
        {
            message += ". " + string.Join(", ", tooOld.Select(m => m.Name))
                       + " must be rebuilt against the BarakoCMS.Abstractions package this core ships with: "
                       + "contract v2 removed ConfigureMarten, the Marten-typed SeedAsync, the session overloads of "
                       + "CapabilityDefaults.GrantAsync and the session on the content hook context, and a module "
                       + $"built against them would not have them called. See {UpgradeGuide}";
        }

        if (tooNew.Count > 0)
        {
            message += ". " + string.Join(", ", tooNew.Select(m => m.Name))
                       + " asks for a newer contract than this core implements: update the module, "
                       + "or run a core that implements its contract version.";
        }

        return message;
    }

    /// <summary>
    /// Why a module that states no contract version was built against an older one, or null. The
    /// assembly's own references decide: one that references <c>BarakoCMS.Abstractions</c> below
    /// <see cref="MinimumAbstractions"/> was compiled against the old members.
    /// </summary>
    /// <remarks>
    /// A module that references no <c>BarakoCMS.Abstractions</c> at all names the contract through
    /// the <c>barakoCMS</c> assembly, which is how every module built before the contract package
    /// existed does. Those are not refused as a class, because core keeps their types resolving
    /// through type forwards and one that overrides nothing that was removed is unaffected. One that
    /// overrides <c>ConfigureMarten</c> or the session <c>SeedAsync</c> is refused, because those
    /// would never be called.
    /// </remarks>
    /// <param name="moduleType">The module's type.</param>
    /// <param name="references">The assemblies the module's assembly references.</param>
    internal static string? OlderContractReason(Type moduleType, IEnumerable<AssemblyName> references)
    {
        var abstractions = references.FirstOrDefault(r => r.Name == AbstractionsName);
        if (abstractions?.Version is { } built)
        {
            return built < MinimumAbstractions
                ? $"built against {AbstractionsName} {built.ToString(3)}, before contract v{ModuleContract.MinimumSupported}"
                : null;
        }

        return DeclaresRemovedMember(moduleType) is { } member
            ? $"overrides {member}, which contract v{ModuleContract.MinimumSupported} removed"
            : null;
    }

    /// <summary>
    /// What to add to the warning for a library the host skips because a type in it cannot load,
    /// when that library was built against an older contract. Empty otherwise.
    /// </summary>
    public static string SkippedAdvice(Assembly assembly) => SkippedAdvice(assembly.GetReferencedAssemblies());

    /// <summary>The same decision over the references alone.</summary>
    /// <remarks>
    /// An assembly with no <c>BarakoCMS.Abstractions</c> reference names the contract through
    /// <c>barakoCMS</c>, so the major version of that reference stands in: anything built against a
    /// core older than this contract's package is older than the contract.
    /// </remarks>
    internal static string SkippedAdvice(IEnumerable<AssemblyName> references)
    {
        var list = references.ToList();
        var abstractions = list.FirstOrDefault(r => r.Name == AbstractionsName)?.Version;
        var core = list.FirstOrDefault(r => r.Name == "barakoCMS")?.Version;

        string? against = null;
        if (abstractions is not null)
        {
            if (abstractions < MinimumAbstractions)
            {
                against = $"{AbstractionsName} {abstractions.ToString(3)}";
            }
        }
        else if (core is not null && core.Major < MinimumAbstractions.Major)
        {
            against = $"barakoCMS {core.ToString(3)}";
        }

        return against is null
            ? string.Empty
            : $" It was built against {against}, which is an older module contract than v{ModuleContract.MinimumSupported}, "
              + $"and has to be rebuilt against the 6.0 BarakoCMS.Abstractions package. See {UpgradeGuide}";
    }

    /// <summary>
    /// One line naming the modules that state no contract version, or null when every one does.
    /// </summary>
    public static string? UnstatedLine(IReadOnlyList<IBarakoModule> modules)
    {
        var unstated = modules.Where(m => m.ContractVersion == 0).Select(m => m.Name).Order(StringComparer.Ordinal).ToList();
        return unstated.Count == 0
            ? null
            : $"Modules that state no ContractVersion are accepted without a check of the contract they were built against: "
              + $"{string.Join(", ", unstated)}. A module states it with 'public int ContractVersion => ModuleContract.Version;'.";
    }

    private static string? DeclaresRemovedMember(Type moduleType)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        foreach (var method in moduleType.GetMethods(flags))
        {
            var parameters = method.GetParameters();
            if (method.Name == "ConfigureMarten" && parameters is [{ ParameterType.FullName: "Marten.StoreOptions" }])
            {
                return "ConfigureMarten(StoreOptions)";
            }

            if (method.Name == "SeedAsync" && parameters is [{ ParameterType.FullName: "Marten.IDocumentSession" }, ..])
            {
                return "SeedAsync(IDocumentSession, IServiceProvider, CancellationToken)";
            }
        }

        return null;
    }
}
