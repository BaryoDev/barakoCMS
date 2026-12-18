using System.Reflection;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// CLAUDE.md section 6 defines the package's public surface as a boundary rather than as whatever
/// happens to be marked public, and puts everything under Features/ outside it: the endpoints, their
/// request and response records and their validators are how this host implements the API, not
/// something another assembly compiles against.
///
/// That boundary was established by widening nothing and narrowing a lot, and the compiler cannot
/// hold it: adding an accessibility keyword is legal, silent, and permanent once released, because
/// a type that ships public cannot be made internal again inside a major version.
///
/// The contract now lives in its own assembly, so the scan covers both: a public Features type is
/// out of scope wherever it is declared.
/// </summary>
public class PublicSurfaceTests
{
    private static readonly Assembly Core = typeof(barakoCMS.Data.DataSeeder).Assembly;
    private static readonly Assembly Contract = typeof(barakoCMS.Modules.IBarakoModule).Assembly;

    private static readonly Assembly[] Both = [Core, Contract];

    // The documented extension point. A module author implements IWorkflowAction, so it is contract
    // rather than accident. WorkflowActionResult is the outcome an action returns, so it is
    // reachable by necessity once IWorkflowAction is. WorkflowContext is
    // what the runner hands an action, reachable for the same reason.
    private static readonly string[] Allowed =
    [
        "barakoCMS.Features.Workflows.IWorkflowAction",
        "barakoCMS.Features.Workflows.WorkflowActionResult",
        "barakoCMS.Features.Workflows.WorkflowContext",
        // A module registers a wait trigger the way it registers an action, and the trigger hands the
        // runner a WorkflowWaitTarget saying what to wait for, and answers a poll with a WorkflowPollResult.
        "barakoCMS.Features.Workflows.IWorkflowWaitTrigger",
        "barakoCMS.Features.Workflows.WorkflowWaitTarget",
        "barakoCMS.Features.Workflows.WorkflowPollResult",
    ];

    // Without this the two fields can silently become one assembly again, and every assertion below
    // would then be checking half of what it claims to check.
    [Fact]
    public void The_contract_and_the_core_are_separate_assemblies()
    {
        Contract.Should().NotBeSameAs(Core,
            "the contract ships as BarakoCMS.Abstractions so a module can compile against it without "
          + "the host. If these are one assembly again the split was undone");

        Contract.GetName().Name.Should().Be("BarakoCMS.Abstractions");
        Core.GetName().Name.Should().Be("barakoCMS");
    }

    [Fact]
    public void No_feature_slice_is_public_beyond_the_two_documented_extension_points()
    {
        var exported = Both
            .SelectMany(a => a.GetExportedTypes())
            .Where(t => t.FullName is not null && t.FullName.StartsWith("barakoCMS.Features.", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .Where(name => !Allowed.Contains(name))
            .OrderBy(name => name)
            .ToArray();

        exported.Should().BeEmpty(
            "everything under Features/ is out of scope for the section 6 stability rule, so a public "
          + "one there is a contract nobody agreed to and cannot be withdrawn until the next major. "
          + "If the type is genuinely an extension point, add it to Allowed here and to section 6, "
          + "which makes the widening a reviewable line in the diff rather than a keyword");
    }

    // The control. Without it a typo in the namespace filter finds nothing and the assertion above
    // passes on an empty set, which is the shape of gate this project has been bitten by repeatedly.
    [Fact]
    public void The_documented_extension_points_are_actually_public()
    {
        var exported = Both.SelectMany(a => a.GetExportedTypes()).Select(t => t.FullName).ToArray();

        exported.Should().NotBeEmpty("both assemblies export types, so an empty scan is a broken scan");
        exported.Should().Contain(Allowed[0], "a module author implements this, so it has to be reachable");
        exported.Should().Contain(Allowed[1], "and resolve the engine that runs it");
        exported.Should().Contain(Allowed[2], "and return the outcome type the interface is declared in terms of");
    }

    // FastEndpoints discovers internal endpoint classes, and InternalsVisibleTo covers the tests, so
    // the narrowing costs nothing at runtime. Asserted rather than assumed, because if discovery ever
    // stopped finding internal endpoints the fix would look like "make them public again".
    [Fact]
    public void Feature_endpoints_still_exist_as_internal_types()
    {
        var endpoints = Core.GetTypes()
            .Count(t => t.FullName is not null
                     && t.FullName.StartsWith("barakoCMS.Features.", StringComparison.Ordinal)
                     && t.Name == "Endpoint");

        endpoints.Should().BeGreaterThan(20,
            "the slices are still there and still internal. A small number here means either the "
          + "endpoints moved or they were made public, and both change what the assertion above proves");
    }

    // D32's four operations. They ship as package surface before anything implements them, so what
    // is pinned here is the contract itself and not a side effect of the framework behind it.
    private static readonly Type[] DurableWorkSeams =
    [
        typeof(barakoCMS.Core.Interfaces.IDurableOutbox),
        typeof(barakoCMS.Core.Interfaces.IDurableRuns),
        typeof(barakoCMS.Core.Interfaces.IDurableMessageHandler<>),
        typeof(barakoCMS.Core.Interfaces.DurableMessageContext),
        typeof(barakoCMS.Core.Interfaces.DurableWorkConflictException),
    ];

    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static string NameOf(Type type) => type.IsGenericType
        ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(", ", type.GetGenericArguments().Select(NameOf))}>"
        : type.Name;

    private static string Parameters(MethodBase method) =>
        string.Join(", ", method.GetParameters().Select(p => $"{NameOf(p.ParameterType)} {p.Name}"));

    private static string Constraints(Type[] genericArguments)
    {
        var clauses = new List<string>();

        foreach (var argument in genericArguments.Where(a => a.IsGenericParameter))
        {
            var parts = new List<string>();
            var attributes = argument.GenericParameterAttributes;

            if (attributes.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint))
            {
                parts.Add("class");
            }

            if (attributes.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint))
            {
                parts.Add("struct");
            }

            parts.AddRange(argument.GetGenericParameterConstraints().Select(NameOf));

            if (attributes.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint))
            {
                parts.Add("new()");
            }

            if (parts.Count > 0)
            {
                clauses.Add($" where {argument.Name} : {string.Join(", ", parts)}");
            }
        }

        return string.Concat(clauses);
    }

    private static Type[] OwnBases(Type type)
    {
        var inherited = type.BaseType?.GetInterfaces() ?? Type.EmptyTypes;
        var bases = new List<Type>();

        if (type.BaseType is { } parent && parent != typeof(object))
        {
            bases.Add(parent);
        }

        bases.AddRange(type.GetInterfaces().Except(inherited));
        return bases.ToArray();
    }

    /// <summary>
    /// One type as text: its kind, arity, constraints and bases, then every public constructor,
    /// property and method it declares, static ones included.
    /// </summary>
    private static IEnumerable<string> Shape(Type type)
    {
        var name = NameOf(type);
        var kind = type.IsInterface ? "interface" : type.IsSealed ? "sealed class" : "class";
        var bases = OwnBases(type);
        var inherits = bases.Length == 0 ? string.Empty : " : " + string.Join(", ", bases.Select(NameOf));

        yield return $"{kind} {name}{inherits}{Constraints(type.GetGenericArguments())}";

        foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return $"{name}..ctor({Parameters(constructor)})";
        }

        foreach (var property in type.GetProperties(Declared))
        {
            var required = property.CustomAttributes.Any(a => a.AttributeType.Name == "RequiredMemberAttribute")
                ? "required "
                : string.Empty;
            var get = property.GetMethod is { IsPublic: true } ? "get; " : string.Empty;
            var set = string.Empty;

            if (property.SetMethod is { IsPublic: true } setter)
            {
                var init = setter.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.Name == "IsExternalInit");
                set = init ? "init; " : "set; ";
            }

            yield return $"{name}.{required}{NameOf(property.PropertyType)} {property.Name} {{ {get}{set}}}";
        }

        foreach (var method in type.GetMethods(Declared).Where(m => !m.IsSpecialName))
        {
            var modifier = method.IsStatic ? "static " : string.Empty;
            var arity = method.IsGenericMethodDefinition
                ? $"<{string.Join(", ", method.GetGenericArguments().Select(a => a.Name))}>"
                : string.Empty;

            yield return $"{name}.{modifier}{method.Name}{arity}({Parameters(method)}): {NameOf(method.ReturnType)}"
                + Constraints(method.GetGenericArguments());
        }
    }

    /// <summary>Every type a seam names anywhere a consumer compiles against it.</summary>
    private static IEnumerable<Type> Named(Type type)
    {
        var named = new List<Type>();

        if (type.BaseType is { } parent)
        {
            named.Add(parent);
        }

        named.AddRange(type.GetInterfaces());
        named.AddRange(ConstraintTypes(type.GetGenericArguments()));
        named.AddRange(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType));
        named.AddRange(type.GetProperties(Declared).Select(p => p.PropertyType));

        foreach (var method in type.GetMethods(Declared))
        {
            named.Add(method.ReturnType);
            named.AddRange(method.GetParameters().Select(p => p.ParameterType));
            named.AddRange(ConstraintTypes(method.GetGenericArguments()));
        }

        return named.SelectMany(Flatten).Where(t => !t.IsGenericParameter);
    }

    private static IEnumerable<Type> ConstraintTypes(Type[] genericArguments) =>
        genericArguments.Where(a => a.IsGenericParameter).SelectMany(a => a.GetGenericParameterConstraints());

    private static IEnumerable<Type> Flatten(Type type) => type.IsGenericType
        ? type.GetGenericArguments().SelectMany(Flatten).Prepend(type)
        : new[] { type };

    [Fact]
    public void The_durable_work_seams_are_public_types_of_the_contract_assembly()
    {
        DurableWorkSeams.Should().HaveCount(5);

        foreach (var seam in DurableWorkSeams)
        {
            seam.Assembly.Should().BeSameAs(Contract, $"{seam.Name} is what a module compiles against");
            seam.IsPublic.Should().BeTrue($"{seam.Name} is package surface");
            seam.Namespace.Should().Be("barakoCMS.Core.Interfaces");
        }

        var durable = Contract.GetExportedTypes()
            .Where(t => t.Name.Contains("Durable", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .ToArray();

        durable.Should().HaveCount(5, "a sixth durable work type is a widening of the contract, to be added here on purpose");
        durable.Should().BeEquivalentTo(DurableWorkSeams.Select(t => t.FullName!).ToArray());
    }

    // A member that ships cannot be removed or changed inside a major version, so a change to any
    // line here is a breaking change to the package surface and an addition is a decision. The text
    // carries what a consumer compiles against: kind, arity, constraints, bases, constructors,
    // required and init, static members, parameter names and types, and return types.
    [Fact]
    public void The_durable_work_seams_have_exactly_the_shape_they_shipped_with()
    {
        var shape = DurableWorkSeams.SelectMany(Shape).ToArray();

        var shipped = new[]
        {
            "interface IDurableOutbox",
            "IDurableOutbox.EnqueueAsync<TMessage>(TMessage message, CancellationToken cancellationToken): Task<String> where TMessage : class",
            "IDurableOutbox.ScheduleAsync<TMessage>(TMessage message, DateTimeOffset dueAt, CancellationToken cancellationToken): Task<String> where TMessage : class",
            "interface IDurableRuns",
            "IDurableRuns.StartAsync<TMessage>(String runId, TMessage message, CancellationToken cancellationToken): Task<Boolean> where TMessage : class",
            "IDurableRuns.WaitAsync<TMessage>(String waitKey, DateTimeOffset timeoutAt, TMessage onTimeout, CancellationToken cancellationToken): Task<Boolean> where TMessage : class",
            "IDurableRuns.ResumeAsync<TMessage>(String waitKey, TMessage message, CancellationToken cancellationToken): Task<Boolean> where TMessage : class",
            "interface IDurableMessageHandler<TMessage> where TMessage : class",
            "IDurableMessageHandler<TMessage>.HandleAsync(TMessage message, DurableMessageContext context, CancellationToken cancellationToken): Task",
            "sealed class DurableMessageContext",
            "DurableMessageContext..ctor()",
            "DurableMessageContext.required String Tenant { get; init; }",
            "DurableMessageContext.required String MessageId { get; init; }",
            "sealed class DurableWorkConflictException : Exception",
            "DurableWorkConflictException..ctor(String message)",
            "DurableWorkConflictException..ctor(String message, Exception innerException)",
        };

        shape.Should().HaveCount(shipped.Length);
        shape.Should().BeEquivalentTo(shipped);
    }

    // What a module moves an entry through its lifecycle with. Released, these freeze for a major.
    private static readonly Type[] TransitionSeam =
    [
        typeof(barakoCMS.Core.Interfaces.IContentTransitioner),
        typeof(barakoCMS.Core.Interfaces.ContentTransitionActor),
        typeof(barakoCMS.Core.Interfaces.ContentTransitionOptions),
        typeof(barakoCMS.Core.Interfaces.ContentTransitionResult),
        typeof(barakoCMS.Core.Interfaces.ContentTransitionOutcome),
    ];

    [Fact]
    public void The_transition_seam_is_five_public_types_of_the_contract_assembly()
    {
        TransitionSeam.Should().HaveCount(5);

        foreach (var type in TransitionSeam)
        {
            type.Assembly.Should().BeSameAs(Contract, $"{type.Name} is what a module compiles against");
            type.IsPublic.Should().BeTrue($"{type.Name} is package surface");
            type.Namespace.Should().Be("barakoCMS.Core.Interfaces");
        }

        var transition = Contract.GetExportedTypes()
            .Where(t => t.Name.Contains("ContentTransition", StringComparison.Ordinal))
            .Where(t => t.Namespace == "barakoCMS.Core.Interfaces")
            // The hook context's record of the move in progress. It belongs to IContentLifecycleHook,
            // not to what a module calls to transition an entry.
            .Where(t => t != typeof(barakoCMS.Core.Interfaces.ContentTransition))
            .Select(t => t.FullName!)
            .ToArray();

        transition.Should().HaveCount(5, "a sixth transition type is a widening of the contract, to be added here on purpose");
        transition.Should().BeEquivalentTo(TransitionSeam.Select(t => t.FullName!).ToArray());
    }

    // The same pin as the durable work seams, for the same reason. What is not here is not public:
    // the result's factories and the actor's recorded id are internal to the core, so a line for
    // either appearing in the shape is a widening somebody has to mean.
    [Fact]
    public void The_transition_seam_has_exactly_the_shape_it_shipped_with()
    {
        var shape = TransitionSeam.SelectMany(Shape).ToArray();

        var shipped = new[]
        {
            "interface IContentTransitioner",
            "IContentTransitioner.TransitionAsync(Content content, String transition, ContentTransitionActor actor, ContentTransitionOptions options, CancellationToken cancellationToken): Task<ContentTransitionResult>",
            "sealed class ContentTransitionActor",
            "ContentTransitionActor.Nullable<Guid> UserId { get; }",
            "ContentTransitionActor.String SystemName { get; }",
            "ContentTransitionActor.Boolean IsSystem { get; }",
            "ContentTransitionActor.static ForUser(Guid userId): ContentTransitionActor",
            "ContentTransitionActor.static ForSystem(String name): ContentTransitionActor",
            "sealed class ContentTransitionOptions",
            "ContentTransitionOptions..ctor()",
            "ContentTransitionOptions.IReadOnlyDictionary<String, Object> Data { get; init; }",
            "ContentTransitionOptions.Boolean SkipPermissionChecks { get; init; }",
            "sealed class ContentTransitionResult",
            "ContentTransitionResult.ContentTransitionOutcome Outcome { get; }",
            "ContentTransitionResult.Boolean Succeeded { get; }",
            "ContentTransitionResult.IReadOnlyList<String> Errors { get; }",
            "ContentTransitionResult.String Transition { get; }",
            "ContentTransitionResult.String FromState { get; }",
            "ContentTransitionResult.String ToState { get; }",
            "sealed class ContentTransitionOutcome : Enum",
        };

        shape.Should().HaveCount(shipped.Length);
        shape.Should().BeEquivalentTo(shipped);

        typeof(barakoCMS.Core.Interfaces.ContentTransitionActor)
            .GetField(nameof(barakoCMS.Core.Interfaces.ContentTransitionActor.MaxSystemNameLength))!
            .GetRawConstantValue().Should().Be(64, "a constant is compiled into the caller, so its value is contract too");
    }

    // Shape does not read an enum's members, and a stored or logged number means what it meant when
    // it was written. Zero is the value nobody set, and it is not the success.
    [Fact]
    public void The_transition_outcomes_keep_their_names_and_numbers()
    {
        var outcomes = Enum.GetValues<barakoCMS.Core.Interfaces.ContentTransitionOutcome>()
            .Select(o => $"{o} = {(int)o}")
            .ToArray();

        outcomes.Should().HaveCount(6);
        outcomes.Should().Equal("Unknown = 0", "Transitioned = 1", "Forbidden = 2", "Invalid = 3", "Conflict = 4", "RuleFailed = 5");
    }

    // D34 for these seams: no Marten, Wolverine, FastEndpoints or ASP.NET type anywhere a consumer
    // compiles against one (a parameter, a return, a property, a base, a constraint, a constructor),
    // so the framework behind them can change without breaking a module built against them.
    [Fact]
    public void The_durable_work_seams_name_only_contract_and_base_library_types()
    {
        var named = DurableWorkSeams.SelectMany(Named).Distinct().ToArray();

        named.Should().NotBeEmpty("the seams have parameters, so an empty scan is a broken scan");
        named.Should().Contain(typeof(CancellationToken), "every operation takes one, so the scan reached the parameters");
        named.Should().Contain(typeof(barakoCMS.Core.Interfaces.DurableMessageContext), "and the handler's own");
        named.Should().Contain(typeof(Exception), "and the bases");
        named.Should().Contain(typeof(Task<bool>), "and the returns");

        var foreign = named
            .Where(t => t.Assembly != Contract && t.Assembly != typeof(object).Assembly)
            .Select(t => t.FullName)
            .ToArray();

        foreign.Should().BeEmpty(
            "a seam that names a framework's type makes that framework part of what a module compiles "
          + "against, which is what the seams exist to prevent");
    }

    // Console screens (#635). A module declares them through two default members of IBarakoModule, so
    // a module built before they existed still compiles, and the descriptor is package surface from
    // the release that ships it. Records of strings, numbers and lists, so no framework type is named.
    private static readonly Type[] ScreenSeam =
    [
        typeof(barakoCMS.Modules.ModuleScreen),
        typeof(barakoCMS.Modules.ModuleScreenField),
        typeof(barakoCMS.Modules.ModuleScreenAction),
        typeof(barakoCMS.Modules.ModuleScreenKind),
        typeof(barakoCMS.Modules.ModuleScreenSeries),
        typeof(barakoCMS.Modules.ModuleScreenChartType),
        typeof(barakoCMS.Modules.ModuleScreenOption),
        typeof(barakoCMS.Modules.ModuleScreenParameter),
        typeof(barakoCMS.Modules.ModuleScreenParameterType),
        typeof(barakoCMS.Modules.ModuleScreenLink),
        typeof(barakoCMS.Modules.ModuleScreenLinkValue),
        typeof(barakoCMS.Modules.ModuleScreenStat),
        typeof(barakoCMS.Modules.ModuleScreenGoodWhen),
    ];

    [Fact]
    public void The_screen_seam_is_thirteen_public_types_of_the_contract_assembly()
    {
        foreach (var type in ScreenSeam)
        {
            type.Assembly.Should().BeSameAs(Contract, $"{type.Name} is what a module compiles against");
            type.IsPublic.Should().BeTrue($"{type.Name} is package surface");
            type.Namespace.Should().Be("barakoCMS.Modules");
        }

        var screens = Contract.GetExportedTypes()
            .Where(t => t.Namespace == "barakoCMS.Modules" && t.Name.StartsWith("ModuleScreen", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .ToArray();

        screens.Should().BeEquivalentTo(ScreenSeam.Select(t => t.FullName!).ToArray(),
            "a fourteenth screen type is a widening of the contract, to be added here on purpose");
    }

    [Fact]
    public void The_screen_descriptor_keeps_the_parameters_and_kinds_a_module_writes_against()
    {
        Shape(typeof(barakoCMS.Modules.ModuleScreen)).Should().Contain(
        [
            "ModuleScreen..ctor(String Kind, String Slug, String Title, String Capability)",
            "ModuleScreen.String Kind { get; init; }",
            "ModuleScreen.String Slug { get; init; }",
            "ModuleScreen.String Title { get; init; }",
            "ModuleScreen.String Capability { get; init; }",
            "ModuleScreen.String ContentType { get; init; }",
            "ModuleScreen.String Route { get; init; }",
            "ModuleScreen.IReadOnlyList<ModuleScreenField> Fields { get; init; }",
            "ModuleScreen.IReadOnlyList<ModuleScreenAction> Actions { get; init; }",
            "ModuleScreen.Int32 Order { get; init; }",
            "ModuleScreen.Boolean DeploymentWide { get; init; }",
            "ModuleScreen.String ChartType { get; init; }",
            "ModuleScreen.String XField { get; init; }",
            "ModuleScreen.IReadOnlyList<ModuleScreenSeries> Series { get; init; }",
            "ModuleScreen.IReadOnlyList<String> TotalsFields { get; init; }",
            "ModuleScreen.IReadOnlyList<ModuleScreenParameter> Parameters { get; init; }",
            "ModuleScreen.IReadOnlyList<ModuleScreenLink> Links { get; init; }",
            "ModuleScreen.IReadOnlyList<ModuleScreenStat> Stats { get; init; }",
        ]);
        Shape(typeof(barakoCMS.Modules.ModuleScreenStat)).Should().Contain(
            "ModuleScreenStat..ctor(String Field, String Label, String Unit, String PreviousField, String GoodWhen)");
        barakoCMS.Modules.ModuleScreenGoodWhen.All.Should().Equal("up", "down");
        Shape(typeof(barakoCMS.Modules.ModuleScreenSeries)).Should().Contain(
            "ModuleScreenSeries..ctor(String Field, String Label, String Unit)");
        Shape(typeof(barakoCMS.Modules.ModuleScreenField)).Should().Contain(
        [
            "ModuleScreenField..ctor(String Name, String Type, String Label)",
            "ModuleScreenField.IReadOnlyList<ModuleScreenOption> Options { get; init; }",
        ]);
        Shape(typeof(barakoCMS.Modules.ModuleScreenOption)).Should().Contain(
            "ModuleScreenOption..ctor(String Value, String Label)");
        Shape(typeof(barakoCMS.Modules.ModuleScreenParameter)).Should().Contain(
        [
            "ModuleScreenParameter..ctor(String Name, String Type, String Label)",
            "ModuleScreenParameter.String Default { get; init; }",
            "ModuleScreenParameter.Boolean Required { get; init; }",
            "ModuleScreenParameter.IReadOnlyList<ModuleScreenOption> Choices { get; init; }",
            "ModuleScreenParameter.String ChoicesRoute { get; init; }",
        ]);
        Shape(typeof(barakoCMS.Modules.ModuleScreenLink)).Should().Contain(
        [
            "ModuleScreenLink..ctor(String Name, String Label, String Screen)",
            "ModuleScreenLink.IReadOnlyList<ModuleScreenLinkValue> Values { get; init; }",
        ]);
        Shape(typeof(barakoCMS.Modules.ModuleScreenLinkValue)).Should().Contain(
            "ModuleScreenLinkValue..ctor(String Target, String Field)");
        barakoCMS.Modules.ModuleScreenParameterType.All.Should().Equal("string", "int", "date", "bool");
        Shape(typeof(barakoCMS.Modules.ModuleScreenAction)).Should().Contain(
            "ModuleScreenAction..ctor(String Name, String Label, String Method, String Path)");
        barakoCMS.Modules.ModuleScreenKind.All.Should().Equal("list", "form", "detail", "chart", "table", "stats");
        barakoCMS.Modules.ModuleScreenChartType.All.Should().Equal("line", "bar", "pie", "donut");
    }

    [Fact]
    public void The_screen_members_of_IBarakoModule_have_default_implementations()
    {
        foreach (var name in new[] { "ConsoleScreens", "ConsoleRoutePrefix" })
        {
            var getter = typeof(barakoCMS.Modules.IBarakoModule).GetProperty(name)?.GetMethod;

            getter.Should().NotBeNull($"{name} is a member of the module contract");
            getter!.IsAbstract.Should().BeFalse($"{name} has a default, so a module built before it still compiles");
        }
    }

    [Fact]
    public void The_screen_seam_names_only_contract_and_base_library_types()
    {
        var named = ScreenSeam.SelectMany(Named).Distinct().ToArray();

        named.Should().Contain(typeof(string), "the scan reached the parameters");
        named.Should().Contain(typeof(IReadOnlyList<barakoCMS.Modules.ModuleScreenField>), "and the lists");
        named.Where(t => t.Assembly != Contract && t.Assembly != typeof(object).Assembly)
            .Select(t => t.FullName)
            .Should().BeEmpty("a descriptor that names a framework type makes that framework part of what a module compiles against");
    }

    // The config provider seam (#921). A module implements IConfigProvider to put its documents in a
    // configuration document, so the interface and what it is declared in terms of are package
    // surface from the release that ships them.
    private static readonly Type[] ConfigSeam =
    [
        typeof(barakoCMS.Core.Interfaces.IConfigProvider),
        typeof(barakoCMS.Core.Interfaces.ConfigCaller),
        typeof(barakoCMS.Core.Interfaces.ConfigSectionExport),
        typeof(barakoCMS.Core.Interfaces.ConfigSectionPlan),
        typeof(barakoCMS.Core.Interfaces.ConfigChange),
        typeof(barakoCMS.Core.Interfaces.ConfigChangeKind),
    ];

    [Fact]
    public void The_config_seam_is_six_public_types_of_the_contract_assembly()
    {
        ConfigSeam.Should().HaveCount(6);

        foreach (var type in ConfigSeam)
        {
            type.Assembly.Should().BeSameAs(Contract, $"{type.Name} is what a module compiles against");
            type.IsPublic.Should().BeTrue($"{type.Name} is package surface");
            type.Namespace.Should().Be("barakoCMS.Core.Interfaces");
        }

        var config = Contract.GetExportedTypes()
            .Where(t => t.Namespace == "barakoCMS.Core.Interfaces" && t.Name.Contains("Config", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .ToArray();

        config.Should().HaveCount(6, "a seventh config type is a widening of the contract, to be added here on purpose");
        config.Should().BeEquivalentTo(ConfigSeam.Select(t => t.FullName!).ToArray());
    }

    [Fact]
    public void The_config_seam_has_exactly_the_shape_it_shipped_with()
    {
        var shape = ConfigSeam.SelectMany(Shape).ToArray();

        var shipped = new[]
        {
            "interface IConfigProvider",
            "IConfigProvider.String Section { get; }",
            "IConfigProvider.Int32 Order { get; }",
            "IConfigProvider.String ReadCapability { get; }",
            "IConfigProvider.String WriteCapability { get; }",
            "IConfigProvider.Boolean ExportsByDefault { get; }",
            "IConfigProvider.Boolean AppliesAsHost { get; }",
            // Added so an import-only role keeps working: a section whose plan shows nothing stored
            // is planned and applied on its write capability alone. Default true, so no provider changes.
            "IConfigProvider.Boolean PlanShowsStoredValues { get; }",
            "IConfigProvider.ExportAsync(ConfigCaller caller, CancellationToken cancellationToken): Task<ConfigSectionExport>",
            "IConfigProvider.PlanAsync(IReadOnlyDictionary<String, JsonElement> desired, ConfigCaller caller, CancellationToken cancellationToken): Task<ConfigSectionPlan>",
            "IConfigProvider.ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken cancellationToken): Task<IReadOnlyList<String>>",
            "sealed class ConfigCaller",
            "ConfigCaller.ConfigCaller System { get; }",
            "ConfigCaller.ClaimsPrincipal Principal { get; }",
            "ConfigCaller.Boolean IsSystem { get; }",
            // Added with the types filter of config export: a caller carries the narrowing, so the
            // provider interface stays as it shipped.
            "ConfigCaller.IReadOnlySet<String> ExportTypes { get; }",
            "ConfigCaller.static ForUser(ClaimsPrincipal principal): ConfigCaller",
            "ConfigCaller.WithExportTypes(IEnumerable<String> names): ConfigCaller",
            "sealed class ConfigSectionExport",
            "ConfigSectionExport..ctor()",
            "ConfigSectionExport.required IReadOnlyDictionary<String, JsonElement> Documents { get; init; }",
            "ConfigSectionExport.IReadOnlyList<String> Gaps { get; init; }",
            "sealed class ConfigSectionPlan",
            "ConfigSectionPlan..ctor()",
            "ConfigSectionPlan.required String Section { get; init; }",
            "ConfigSectionPlan.IReadOnlyList<ConfigChange> Changes { get; init; }",
            "ConfigSectionPlan.IReadOnlyList<String> Errors { get; init; }",
            "ConfigSectionPlan.IReadOnlyList<String> Refusals { get; init; }",
            "ConfigSectionPlan.IReadOnlyList<String> Conflicts { get; init; }",
            "ConfigSectionPlan.IReadOnlyList<String> Notes { get; init; }",
            "sealed class ConfigChange",
            "ConfigChange..ctor()",
            "ConfigChange.required String Key { get; init; }",
            "ConfigChange.required ConfigChangeKind Kind { get; init; }",
            "ConfigChange.required String Summary { get; init; }",
            "ConfigChange.IReadOnlyList<String> Details { get; init; }",
            "ConfigChange.Nullable<JsonElement> Desired { get; init; }",
            "sealed class ConfigChangeKind : Enum",
        };

        shape.Should().HaveCount(shipped.Length);
        shape.Should().BeEquivalentTo(shipped);
    }

    // A stored or logged number means what it meant when it was written, and zero is nobody's answer.
    [Fact]
    public void The_config_change_kinds_keep_their_names_and_numbers()
    {
        var kinds = Enum.GetValues<barakoCMS.Core.Interfaces.ConfigChangeKind>().Select(k => $"{k} = {(int)k}").ToArray();

        kinds.Should().HaveCount(4);
        kinds.Should().Equal("Unknown = 0", "Create = 1", "Change = 2", "Destructive = 3");
    }

    // D34 again: what a provider compiles against is the contract and the base library, and the two
    // base library types beyond CoreLib it names are JSON and claims, neither a framework.
    [Fact]
    public void The_config_seam_names_only_contract_and_base_library_types()
    {
        var named = ConfigSeam.SelectMany(Named).Distinct().ToArray();

        named.Should().NotBeEmpty("the seam has parameters, so an empty scan is a broken scan");
        named.Should().Contain(typeof(System.Text.Json.JsonElement), "documents are JSON, so the scan reached them");
        named.Should().Contain(typeof(CancellationToken));

        var allowed = new[] { Contract, typeof(object).Assembly, typeof(System.Text.Json.JsonElement).Assembly, typeof(System.Security.Claims.ClaimsPrincipal).Assembly };
        var foreign = named.Where(t => !allowed.Contains(t.Assembly)).Select(t => t.FullName).ToArray();

        foreign.Should().BeEmpty("a provider must not compile against Marten, FastEndpoints or ASP.NET through the seam");
    }

    // Dashboard tile sources (#1202). A module adds a data source for a dashboard tile through a default member of
    // IBarakoModule, so a module built before it still compiles and the contract number does not move. The tile is
    // still drawn as one of the three kinds core has, so none of this names a drawing.
    private static readonly Type[] TileSourceSeam =
    [
        typeof(barakoCMS.Modules.IModuleScreenTileSources),
        typeof(barakoCMS.Modules.IScreenTileSource),
        typeof(barakoCMS.Modules.ScreenTileShapeInfo),
        typeof(barakoCMS.Modules.ScreenTileContext),
        typeof(barakoCMS.Modules.ScreenTileData),
    ];

    [Fact]
    public void The_tile_source_seam_is_five_public_types_of_the_contract_assembly()
    {
        TileSourceSeam.Should().HaveCount(5);

        foreach (var type in TileSourceSeam)
        {
            type.Assembly.Should().BeSameAs(Contract, $"{type.Name} is what a module compiles against");
            type.IsPublic.Should().BeTrue($"{type.Name} is package surface");
            type.Namespace.Should().Be("barakoCMS.Modules");
        }

        var tiles = Contract.GetExportedTypes()
            .Where(t => t.Name.Contains("TileSource", StringComparison.Ordinal) || t.Name.StartsWith("ScreenTile", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .ToArray();

        tiles.Should().HaveCount(5, "a sixth tile type is a widening of the contract, to be added here on purpose");
        tiles.Should().BeEquivalentTo(TileSourceSeam.Select(t => t.FullName!).ToArray());
    }

    [Fact]
    public void The_tile_source_seam_has_exactly_the_shape_it_shipped_with()
    {
        var shape = TileSourceSeam.SelectMany(Shape).ToArray();

        shape.Should().Contain("interface IModuleScreenTileSources");
        shape.Should().Contain("IModuleScreenTileSources.Add<TSource>(String name): Void where TSource : class, IScreenTileSource");
        shape.Should().Contain("interface IScreenTileSource");
        shape.Should().Contain("IScreenTileSource.Validate(IReadOnlyDictionary<String, String> settings, ScreenTileShapeInfo shape): IReadOnlyList<String>");
        shape.Should().Contain("IScreenTileSource.ComputeAsync(ScreenTileContext context, CancellationToken ct): Task<ScreenTileData>");
        shape.Should().Contain(
            "ScreenTileShapeInfo..ctor(String Kind, String Measure, String ChartType, IReadOnlyList<String> Series, Boolean BindsFrom, Boolean BindsTo)");
        shape.Should().Contain(
            "ScreenTileContext..ctor(ClaimsPrincipal Caller, String Tenant, IReadOnlyDictionary<String, String> Settings, Nullable<DateOnly> From, Nullable<DateOnly> To)");
        shape.Should().Contain(
            "ScreenTileData..ctor(IReadOnlyList<IReadOnlyDictionary<String, Object>> Rows, IReadOnlyDictionary<String, Object> Totals, IReadOnlyList<String> GroupColumns, IReadOnlyList<String> MeasureColumns)");
        shape.Where(l => l.StartsWith("IModuleScreenTileSources.", StringComparison.Ordinal)).Should().HaveCount(1, "the interface has the one method");
        shape.Where(l => l.StartsWith("IScreenTileSource.", StringComparison.Ordinal)).Should().HaveCount(2, "and this one two");
    }

    [Fact]
    public void The_tile_source_member_of_IBarakoModule_has_a_default_implementation_and_the_contract_stays_at_2()
    {
        var method = typeof(barakoCMS.Modules.IBarakoModule).GetMethod("ConfigureScreenTileSources");

        method.Should().NotBeNull("it is a member of the module contract");
        method!.IsAbstract.Should().BeFalse("it has a default, so a module built before it still compiles");
        method.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(barakoCMS.Modules.IModuleScreenTileSources));
        barakoCMS.Modules.ModuleContract.Version.Should().Be(2, "adding a member with a default does not move the number");
    }

    [Fact]
    public void The_tile_source_seam_names_only_contract_and_base_library_types()
    {
        var named = TileSourceSeam.SelectMany(Named).Distinct().ToArray();

        named.Should().NotBeEmpty("the seam has parameters, so an empty scan is a broken scan");
        named.Should().Contain(typeof(System.Security.Claims.ClaimsPrincipal), "the caller is a principal, so the scan reached the context");
        named.Should().Contain(typeof(Task<barakoCMS.Modules.ScreenTileData>), "and the return");

        var allowed = new[] { Contract, typeof(object).Assembly, typeof(System.Security.Claims.ClaimsPrincipal).Assembly };
        named.Where(t => !allowed.Contains(t.Assembly)).Select(t => t.FullName).Should().BeEmpty(
            "a source must not compile against Marten, FastEndpoints or ASP.NET through the seam");
    }

    // Kinds a module adds to the test cases of a configuration (#1205). A module adds a kind of expected outcome and a kind
    // of when event through a default member of IBarakoModule, so a module built before it still compiles and the contract
    // number does not move. What a kind is handed names no service, session, store or tenant, which is how a kind is held to
    // the scratch tenant of a run.
    private static readonly Type[] ConfigTestSeam =
    [
        typeof(barakoCMS.Modules.IModuleConfigTests),
        typeof(barakoCMS.Modules.IConfigTestExpectation),
        typeof(barakoCMS.Modules.IConfigTestEvent),
        typeof(barakoCMS.Modules.IConfigTestEventContext),
        typeof(barakoCMS.Modules.ConfigTestDifference),
        typeof(barakoCMS.Modules.ConfigTestJudgement),
        typeof(barakoCMS.Modules.ConfigTestRunSummary),
        typeof(barakoCMS.Modules.ConfigTestStepSummary),
        typeof(barakoCMS.Modules.ConfigTestEntryState),
        typeof(barakoCMS.Modules.ConfigTestSaveResult),
    ];

    [Fact]
    public void The_config_test_kind_seam_is_ten_public_types_of_the_contract_assembly()
    {
        ConfigTestSeam.Should().HaveCount(10);

        foreach (var type in ConfigTestSeam)
        {
            type.Assembly.Should().BeSameAs(Contract, $"{type.Name} is what a module compiles against");
            type.IsPublic.Should().BeTrue($"{type.Name} is package surface");
            type.Namespace.Should().Be("barakoCMS.Modules");
        }

        var kinds = Contract.GetExportedTypes()
            .Where(t => t.Name.Contains("ConfigTest", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .ToArray();

        kinds.Should().HaveCount(10, "an eleventh type is a widening of the contract, to be added here on purpose");
        kinds.Should().BeEquivalentTo(ConfigTestSeam.Select(t => t.FullName!).ToArray());
    }

    [Fact]
    public void The_config_test_kind_seam_has_exactly_the_shape_it_shipped_with()
    {
        var shape = ConfigTestSeam.SelectMany(Shape).ToArray();

        shape.Should().Contain("IModuleConfigTests.AddExpectation(String key, IConfigTestExpectation kind): Void");
        shape.Should().Contain("IModuleConfigTests.AddEvent(String name, IConfigTestEvent kind): Void");
        shape.Should().Contain("IConfigTestExpectation.Validate(JsonElement value): IReadOnlyList<String>");
        shape.Should().Contain(
            "IConfigTestExpectation.JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct): Task<IReadOnlyList<ConfigTestDifference>>");
        shape.Should().Contain("IConfigTestEvent.Validate(JsonElement fields): IReadOnlyList<String>");
        shape.Should().Contain("IConfigTestEvent.RaiseAsync(IConfigTestEventContext context, CancellationToken ct): Task<String>");
        shape.Should().Contain("IConfigTestEventContext.JsonElement Fields { get; }");
        shape.Should().Contain("IConfigTestEventContext.EntryId(String name): Nullable<Guid>");
        shape.Should().Contain(
            "IConfigTestEventContext.SaveEntryAsync(String name, String type, IReadOnlyDictionary<String, Object> data, CancellationToken ct): Task<ConfigTestSaveResult>");
        shape.Should().Contain("IConfigTestEventContext.QueueWorkflowsAsync(Guid entryId, String trigger, CancellationToken ct): Task");
        shape.Should().Contain("IConfigTestEventContext.Record(String kind, IReadOnlyDictionary<String, String> fields): Boolean");
        shape.Should().Contain("ConfigTestDifference..ctor(String Expected, String Actual, String Path)");
        shape.Should().Contain(
            "ConfigTestJudgement..ctor(IReadOnlyList<CapturedOutbound> Captured, IReadOnlyList<ConfigTestRunSummary> Runs, IReadOnlyDictionary<String, ConfigTestEntryState> Entries)");
        shape.Where(l => l.StartsWith("IModuleConfigTests.", StringComparison.Ordinal)).Should().HaveCount(2, "the interface has the two methods");
        shape.Where(l => l.StartsWith("IConfigTestExpectation.", StringComparison.Ordinal)).Should().HaveCount(2);
        shape.Where(l => l.StartsWith("IConfigTestEvent.", StringComparison.Ordinal)).Should().HaveCount(2);
        shape.Where(l => l.StartsWith("IConfigTestEventContext.", StringComparison.Ordinal)).Should().HaveCount(5);
    }

    [Fact]
    public void The_config_test_kind_member_of_IBarakoModule_has_a_default_implementation_and_the_contract_stays_at_2()
    {
        var method = typeof(barakoCMS.Modules.IBarakoModule).GetMethod("ConfigureConfigTests");

        method.Should().NotBeNull("it is a member of the module contract");
        method!.IsAbstract.Should().BeFalse("it has a default, so a module built before it still compiles");
        method.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(barakoCMS.Modules.IModuleConfigTests));
        barakoCMS.Modules.ModuleContract.Version.Should().Be(2, "adding a member with a default does not move the number");
    }

    [Fact]
    public void The_config_test_kind_seam_names_no_type_of_the_host_and_only_system_types_that_hold_data()
    {
        var named = ConfigTestSeam.SelectMany(Named).Distinct().ToArray();

        named.Should().NotBeEmpty("the seam has parameters, so an empty scan is a broken scan");
        named.Should().Contain(typeof(System.Text.Json.JsonElement), "the value of a case is JSON, so the scan reached it");
        named.Should().Contain(typeof(barakoCMS.Core.Interfaces.CapturedOutbound), "and what the capture kept");

        var allowed = new[] { Contract, typeof(System.Text.Json.JsonElement).Assembly };
        named.Where(t => !allowed.Contains(t.Assembly) && t.Assembly != typeof(object).Assembly).Select(t => t.FullName).Should().BeEmpty(
            "a kind must not compile against Marten, ASP.NET or the dependency injection container through the seam");

        // The system types the seam names, all of them, from the namespaces that hold data and tasks, and none that reaches out.
        var system = named.Where(t => t.Assembly == typeof(object).Assembly).ToArray();
        system.Should().NotBeEmpty();
        system.Select(t => t.Namespace).Distinct().Should().BeSubsetOf(
            ["System", "System.Collections.Generic", "System.Threading", "System.Threading.Tasks"],
            "a type of System.Net, System.IO, System.Reflection or System.Diagnostics is a way out of the scratch tenant");
        system.Should().NotContain(t => t == typeof(IServiceProvider) || t == typeof(Type) || t == typeof(Delegate) || t == typeof(Environment),
            "a kind that holds a service provider can reach the tenant and the senders of the host");
    }

    // Kinds a module adds to the data steps of a solution package (#1204). A module adds a kind through a default member of
    // IBarakoModule, so a module built before it still compiles and the contract number does not move. A kind is handed the
    // data of an entry and the step's own values and answers in plain data, which is how it is held to the fields a step names.
    private static readonly Type[] DataStepSeam =
    [
        typeof(barakoCMS.Modules.IModuleDataSteps),
        typeof(barakoCMS.Modules.IDataStepKind),
    ];

    [Fact]
    public void The_data_step_kind_seam_is_two_public_types_of_the_contract_assembly()
    {
        DataStepSeam.Should().HaveCount(2);

        foreach (var type in DataStepSeam)
        {
            type.Assembly.Should().BeSameAs(Contract, $"{type.Name} is what a module compiles against");
            type.IsPublic.Should().BeTrue($"{type.Name} is package surface");
            type.Namespace.Should().Be("barakoCMS.Modules");
        }

        var kinds = Contract.GetExportedTypes()
            .Where(t => t.Name.Contains("DataStep", StringComparison.Ordinal))
            .Select(t => t.FullName!)
            .ToArray();

        kinds.Should().HaveCount(2, "a third type is a widening of the contract, to be added here on purpose");
        kinds.Should().BeEquivalentTo(DataStepSeam.Select(t => t.FullName!).ToArray());
    }

    [Fact]
    public void The_data_step_kind_seam_has_exactly_the_shape_it_shipped_with()
    {
        var shape = DataStepSeam.SelectMany(Shape).ToArray();

        shape.Should().Contain("interface IModuleDataSteps");
        shape.Should().Contain("IModuleDataSteps.AddKind(String key, IDataStepKind kind): Void");
        shape.Should().Contain("interface IDataStepKind");
        shape.Should().Contain("IDataStepKind.Validate(IReadOnlyList<String> fields, JsonElement with): IReadOnlyList<String>");
        shape.Should().Contain(
            "IDataStepKind.Rewrite(IReadOnlyDictionary<String, Object> entry, IReadOnlyList<String> fields, JsonElement with): IReadOnlyDictionary<String, Object>");
        shape.Where(l => l.StartsWith("IModuleDataSteps.", StringComparison.Ordinal)).Should().HaveCount(1, "the interface has the one method");
        shape.Where(l => l.StartsWith("IDataStepKind.", StringComparison.Ordinal)).Should().HaveCount(2, "and this one two");
    }

    [Fact]
    public void The_data_step_kind_member_of_IBarakoModule_has_a_default_implementation_and_the_contract_stays_at_2()
    {
        var method = typeof(barakoCMS.Modules.IBarakoModule).GetMethod("ConfigureDataSteps");

        method.Should().NotBeNull("it is a member of the module contract");
        method!.IsAbstract.Should().BeFalse("it has a default, so a module built before it still compiles");
        method.GetParameters().Select(p => p.ParameterType).Should().Equal(typeof(barakoCMS.Modules.IModuleDataSteps));
        barakoCMS.Modules.ModuleContract.Version.Should().Be(2, "adding a member with a default does not move the number");
    }

    [Fact]
    public void The_data_step_kind_seam_names_no_type_of_the_host_and_no_system_type_that_reaches_out()
    {
        var named = DataStepSeam.SelectMany(Named).Distinct().ToArray();

        named.Should().NotBeEmpty("the seam has parameters, so an empty scan is a broken scan");
        named.Should().Contain(typeof(System.Text.Json.JsonElement), "the step's values are JSON, so the scan reached them");

        var allowed = new[] { Contract, typeof(System.Text.Json.JsonElement).Assembly };
        named.Where(t => !allowed.Contains(t.Assembly) && t.Assembly != typeof(object).Assembly).Select(t => t.FullName).Should().BeEmpty(
            "a kind must not compile against Marten, ASP.NET or the dependency injection container through the seam");
        named.Where(t => t.Assembly == typeof(object).Assembly).Select(t => t.Namespace).Distinct().Should().BeSubsetOf(
            ["System", "System.Collections.Generic"],
            "a type of System.IO, System.Net, System.Threading or System.Reflection is a way out of the upgrade's transaction");
        named.Should().NotContain(t => t == typeof(IServiceProvider) || t == typeof(Type) || t == typeof(Delegate) || t == typeof(Environment),
            "a kind that holds a service provider can reach the tenant");
    }

    private static readonly string[] MessagingFrameworks =
    [
        "Wolverine", "MassTransit", "NServiceBus", "Rebus", "Brighter", "Hangfire", "Quartz", "Temporalio",
        "RabbitMQ", "Confluent.Kafka", "Azure.Messaging", "AWSSDK.SQS", "AWSSDK.SimpleNotificationService",
    ];

    [Fact]
    public void The_contract_assembly_references_no_messaging_framework()
    {
        var referenced = Contract.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();

        referenced.Should().NotBeEmpty("an empty list means the reflection read nothing");

        var messaging = referenced
            .Where(name => MessagingFrameworks.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        messaging.Should().BeEmpty(
            "whatever runs durable work stands behind the seams in the core's Infrastructure. In the "
          + "contract it would be a dependency of every module");
    }

    /// <summary>
    /// The contract compiles without the host. That is the whole reason it is a separate assembly:
    /// a reference back to the core would make every "is this contract" question a review question
    /// again, and nothing else in the build would notice.
    /// </summary>
    [Fact]
    public void The_contract_assembly_does_not_reference_the_core()
    {
        var referenced = Contract.GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => name is not null)
            .Select(name => name!)
            .ToArray();

        referenced.Should().NotBeEmpty(
            "the contract references the framework and Marten at least, so an empty list means the "
          + "reflection read nothing and the assertion below would hold vacuously");

        referenced.Should().NotContain("barakoCMS",
            "BarakoCMS.Abstractions is what a module compiles against. Referencing the core would "
          + "pull the host back in and put the whole application inside the package contract again");
    }

    /// <summary>
    /// The same rule read from the project file, because the assertion above cannot see a reference
    /// nothing uses yet: the compiler drops an unused one from the assembly's reference list, so a
    /// ProjectReference added today and used tomorrow would land green today.
    /// </summary>
    [Fact]
    public void The_contract_project_references_neither_the_core_nor_a_module()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Directory.Build.props")))
        {
            root = root.Parent;
        }

        root.Should().NotBeNull("the test must be able to find the repository root");

        var csproj = Path.Combine(root!.FullName, "BarakoCMS.Abstractions", "BarakoCMS.Abstractions.csproj");
        File.Exists(csproj).Should().BeTrue("the contract project is where the package surface lives");

        var references = XDocument.Load(csproj)
            .Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToArray();

        references.Should().BeEmpty(
            "the contract is the bottom of the graph. Every other project in this repository "
          + "references it, so any reference out of it is either a cycle or a module leaking into "
          + "the package surface");
    }
}
