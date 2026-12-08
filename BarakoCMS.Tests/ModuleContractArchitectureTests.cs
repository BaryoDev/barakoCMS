using System.Reflection;
using barakoCMS.Core.Interfaces;
using barakoCMS.Modules;
using FluentAssertions;
using Marten;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The module contract names no Marten type, and the members that did are gone. A module compiles
/// against <c>BarakoCMS.Abstractions</c> and reads, seeds, locks and stores through barakoCMS types,
/// so the persistence library can change under it.
/// </summary>
/// <remarks>
/// Two kinds of rule. The first set names each removed member and asserts it is not there, by name,
/// so putting one back fails without this file needing to compile against it. The second scans the
/// public signatures of the guarded types (parameters, return types, generic arguments, property
/// types and constraints) for a type from Marten or from a library Marten brings. A third test holds
/// the Marten-typed helpers outside the guarded types to an allowlist with a reason each, and fails
/// when an entry stops naming a Marten type, so the list can only shrink.
/// </remarks>
public class ModuleContractArchitectureTests
{
    private static readonly Assembly Contract = typeof(IBarakoModule).Assembly;

    /// <summary>Types whose public members may name no Marten type, with no exceptions.</summary>
    private static readonly Type[] Guarded =
    [
        typeof(IBarakoModule),
        typeof(IContentLifecycleHook),
        typeof(IContentHookContext),
        typeof(ContentLifecycleContext),
        typeof(IModuleSeedContext),
        typeof(CapabilityDefaults),
    ];

    /// <summary>
    /// Public types in the module and interface namespaces that still name a Marten type, each with
    /// why. Moving one off Marten is its own change; the test fails when an entry stops needing its
    /// line and when a type outside this list starts naming a Marten type.
    /// </summary>
    private static readonly Dictionary<string, string> AllowedHelpers = new()
    {
        ["barakoCMS.Modules.IModuleSchema"] =
            "registers a module's documents and projections on the store, so For and AddProjection take Marten mapping and projection types",
        ["barakoCMS.Modules.ContentPermissionDefaults"] =
            "GrantAsync(IDocumentSession) is the host's call after a module seeds; a module declares the defaults and never calls it",
        ["barakoCMS.Modules.ModuleWorkflows"] =
            "SeedAsync(IDocumentSession) stores a module's workflow definitions on a session the caller commits; no seed context overload exists yet",
        ["barakoCMS.Core.Interfaces.INumberAllocator"] =
            "allocates inside the caller's transaction, so it takes the session the write commits",
        ["barakoCMS.Core.Interfaces.IExternalNumberLedger"] =
            "records and reads numbers on the caller's session, so a record commits with the write that needed it",
        ["barakoCMS.Core.Interfaces.IContentErasureCascade"] =
            "queues deletes on the erasing session so they commit in the erasure's transaction",
        ["barakoCMS.Core.Interfaces.IOriginSequence"] =
            "reserves a sequence value on the caller's session, inside the write that stamps it",
        ["barakoCMS.Core.Interfaces.IRuleLookup"] =
            "resolves a rule's references on the session the rule runs in",
        ["barakoCMS.Core.Interfaces.RuleContext"] =
            "carries the write's session to the rule engine, which reads other documents in the same unit of work",
    };

    private static readonly string[] ScannedNamespaces = ["barakoCMS.Modules", "barakoCMS.Core.Interfaces"];

    [Fact]
    public void ConfigureMarten_is_not_a_member_of_IBarakoModule()
    {
        AllMethods(typeof(IBarakoModule)).Should().NotContain(m => m.Name == "ConfigureMarten",
            "a module registers documents through ConfigureSchema, which accepts only types it ships");
    }

    [Fact]
    public void A_module_seeds_only_through_the_seed_context()
    {
        var seeds = AllMethods(typeof(IBarakoModule)).Where(m => m.Name == "SeedAsync").ToList();

        seeds.Should().ContainSingle("the context overload is the one seed member");
        seeds[0].GetParameters()[0].ParameterType.Should().Be(typeof(IModuleSeedContext));
    }

    [Fact]
    public void ModuleSeedContexts_is_gone()
    {
        Contract.GetType("barakoCMS.Modules.ModuleSeedContexts").Should().BeNull(
            "it only existed to forward a Marten-typed seed into the context overload");
    }

    [Fact]
    public void ModuleCapabilities_is_gone()
    {
        Contract.GetType("barakoCMS.Modules.ModuleCapabilities").Should().BeNull(
            "its one member took a session, and CapabilityDefaults is the declaration that replaced it");
    }

    [Fact]
    public void CapabilityDefaults_grants_only_through_the_seed_context()
    {
        var grants = typeof(CapabilityDefaults)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.Name == "GrantAsync")
            .ToList();

        grants.Should().ContainSingle("the context overload is the one public grant");
        grants[0].GetParameters()[0].ParameterType.Should().Be(typeof(IModuleSeedContext));
    }

    [Fact]
    public void A_content_hook_implements_BeforeSaveAsync_and_has_no_session_form()
    {
        AllMethods(typeof(IContentLifecycleHook)).Should().NotContain(m => m.Name == "OnBeforeSaveAsync");

        typeof(IContentLifecycleHook).GetMethod("BeforeSaveAsync")!.IsAbstract.Should().BeTrue(
            "a hook that only has the removed member must fail to load, not run as a hook that checks nothing");
    }

    [Fact]
    public void The_hook_context_exposes_no_session()
    {
        typeof(ContentLifecycleContext).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Should().NotContain(p => p.Name == "Session");
        typeof(ContentLifecycleContext).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Should().BeEmpty("only the host holds the session a context is made over");
    }

    [Fact]
    public void The_module_contract_version_moved_past_the_members_removed()
    {
        ModuleContract.MinimumSupported.Should().BeGreaterThan(1,
            "a module built against contract 1 calls members that are gone, so it must be refused at load");
        ModuleContract.Version.Should().BeGreaterThanOrEqualTo(ModuleContract.MinimumSupported);
    }

    [Fact]
    public void No_public_member_of_the_guarded_types_names_a_Marten_type()
    {
        foreach (var type in Guarded)
        {
            Members(type).Should().NotBeEmpty($"{type.Name} has public members, or this scan is looking at nothing");
        }

        var offenders = Guarded
            .SelectMany(type => MartenTypeNames(type).Select(hit => $"{type.Name}.{hit.Member} names {hit.Type}"))
            .ToList();

        offenders.Should().BeEmpty("the module contract reads and writes through barakoCMS types only");
    }

    [Fact]
    public void Only_the_allowed_helpers_name_a_Marten_type()
    {
        var scanned = Contract.GetExportedTypes()
            .Where(t => t.Namespace is { } ns && ScannedNamespaces.Contains(ns))
            .Where(t => !Guarded.Contains(t))
            .ToList();

        scanned.Count.Should().BeGreaterThan(20, "the scan has to find the module and interface types");

        var naming = scanned
            .Where(t => MartenTypeNames(t).Any())
            .Select(t => t.FullName!)
            .ToList();

        naming.Should().BeEquivalentTo(AllowedHelpers.Keys,
            "a type outside the list that names a Marten type is a new Marten dependency in the contract, "
          + "and an entry that no longer does is a line to delete");
        AllowedHelpers.Values.Should().OnlyContain(reason => reason.Length > 20, "each entry says why it stays");
    }

    public interface IControlParameter { Task Run(IDocumentSession session); }

    public interface IControlReturn { Task<IReadOnlyList<IQuerySession>> Run(); }

    public interface IControlProperty { StoreOptions Options { get; } }

    public interface IControlConstraint { void Run<T>() where T : IDocumentSession; }

    public interface IControlArray { void Run(IDocumentStore[] stores); }

    public interface IControlClean { Task Run(IModuleSeedContext context, CancellationToken ct); }

    public sealed class ControlConstructor { public ControlConstructor(IDocumentStore store) { _ = store; } }

    [Theory]
    [InlineData(typeof(IControlParameter))]
    [InlineData(typeof(IControlReturn))]
    [InlineData(typeof(IControlProperty))]
    [InlineData(typeof(IControlConstraint))]
    [InlineData(typeof(IControlArray))]
    [InlineData(typeof(ControlConstructor))]
    public void The_scan_sees_a_Marten_type_wherever_a_signature_can_hold_one(Type control)
    {
        MartenTypeNames(control).Should().NotBeEmpty();
    }

    [Fact]
    public void The_scan_passes_a_type_that_names_no_Marten_type()
    {
        Members(typeof(IControlClean)).Should().NotBeEmpty();
        MartenTypeNames(typeof(IControlClean)).Should().BeEmpty();
    }

    private static IEnumerable<MethodInfo> AllMethods(Type type) =>
        new[] { type }.Concat(type.GetInterfaces()).SelectMany(t => t.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly));

    /// <summary>Every public member of the type and of its interfaces, as name and the types its signature names.</summary>
    private static IEnumerable<(string Member, IEnumerable<Type> Types)> Members(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var t in new[] { type }.Concat(type.GetInterfaces()))
        {
            foreach (var method in t.GetMethods(flags))
            {
                var types = method.GetParameters().Select(p => p.ParameterType).Append(method.ReturnType)
                    .Concat(method.IsGenericMethodDefinition ? method.GetGenericArguments() : []);
                yield return (method.Name, types.SelectMany(Named));
            }

            foreach (var property in t.GetProperties(flags))
            {
                yield return (property.Name, Named(property.PropertyType));
            }

            foreach (var constructor in t.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                yield return (".ctor", constructor.GetParameters().SelectMany(p => Named(p.ParameterType)));
            }

            foreach (var field in t.GetFields(flags))
            {
                yield return (field.Name, Named(field.FieldType));
            }

            foreach (var evt in t.GetEvents(flags))
            {
                yield return (evt.Name, Named(evt.EventHandlerType!));
            }
        }

        foreach (var nested in type.GetNestedTypes(BindingFlags.Public))
        {
            foreach (var member in Members(nested))
            {
                yield return ($"{nested.Name}.{member.Member}", member.Types);
            }
        }
    }

    private static IEnumerable<(string Member, string Type)> MartenTypeNames(Type type) =>
        Members(type).SelectMany(m => m.Types.Where(IsMartenType).Select(t => (m.Member, t.Name)));

    /// <summary>The type itself, its element type, its generic arguments and a type parameter's constraints, all the way down.</summary>
    private static IEnumerable<Type> Named(Type type)
    {
        if (type.HasElementType)
        {
            foreach (var inner in Named(type.GetElementType()!))
            {
                yield return inner;
            }

            yield break;
        }

        yield return type;

        if (type.IsGenericType)
        {
            foreach (var inner in type.GetGenericArguments().SelectMany(Named))
            {
                yield return inner;
            }
        }

        if (type.IsGenericParameter)
        {
            foreach (var inner in type.GetGenericParameterConstraints().SelectMany(Named))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Marten itself, and the libraries it brings whose types appear in its API.</summary>
    private static bool IsMartenType(Type type) =>
        type.Assembly.GetName().Name is { } name
        && (name == "Marten" || name.StartsWith("Marten.", StringComparison.Ordinal)
            || name.StartsWith("JasperFx", StringComparison.Ordinal)
            || name.StartsWith("Weasel", StringComparison.Ordinal)
            || name.StartsWith("Npgsql", StringComparison.Ordinal));
}
