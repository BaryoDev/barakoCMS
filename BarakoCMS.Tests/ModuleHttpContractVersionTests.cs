using barakoCMS.Features.Monitoring.Describe;
using barakoCMS.Modules;
using BarakoCMS.Pages;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// <see cref="IBarakoModule.HttpContractVersion"/>, the number a module gives the HTTP surface of
/// its own endpoints, and how it reaches the describe document.
/// </summary>
public class ModuleHttpContractVersionTests
{
    private sealed class Silent : IBarakoModule
    {
        public string Name => "Silent";
    }

    // The two numbers differ from each other and from the default, so reading the wrong member
    // cannot produce the right answer.
    private sealed class Stated : IBarakoModule
    {
        public string Name => "Stated";

        public int ContractVersion => ModuleContract.Version;

        public int HttpContractVersion => 7;
    }

    [Fact]
    public void A_module_that_states_no_http_version_reports_zero()
    {
        IBarakoModule module = new Silent();

        module.HttpContractVersion.Should().Be(0, "a module written before the member existed still compiles and says nothing");
    }

    [Fact]
    public void The_catalogue_carries_the_http_version_a_module_declared()
    {
        IBarakoModule stated = new Stated();
        IBarakoModule silent = new Silent();

        var catalogue = ModuleCatalogue.Of([stated, silent], [stated]);

        catalogue.Entries.Should().HaveCount(2);
        catalogue.Entries[0].Name.Should().Be("Stated");
        catalogue.Entries[0].HttpContractVersion.Should().Be(7);
        catalogue.Entries[0].ContractVersion.Should().Be(ModuleContract.Version, "the module contract number is a different one and stays where it was");
        catalogue.Entries[1].HttpContractVersion.Should().Be(0);
    }

    [Fact]
    public void The_describe_document_reports_what_each_running_module_declared()
    {
        IBarakoModule stated = new Stated();
        IBarakoModule silent = new Silent();

        var described = DescribeDocument.Modules(ModuleCatalogue.Of([stated, silent], [stated, silent]));

        described.Should().HaveCount(2);
        described.Select(m => (m.Name, m.HttpContractVersion)).Should().Equal([("Silent", 0), ("Stated", 7)]);
    }

    [Fact]
    public void Pages_states_the_number_its_bodies_already_carry()
    {
        IBarakoModule pages = new PagesModule();

        PagesContract.Version.Should().NotBe(0, "zero is the unstated default, so equality below would prove nothing");
        pages.HttpContractVersion.Should().Be(PagesContract.Version,
            "the contract field in each Pages body and the number in the describe document are one number, not two to keep in step");
    }

    /// <summary>
    /// The modules whose routes a renderer, a site or a console calls today. Zero would leave a reader
    /// unable to tell "serves nothing" from "not versioned". Files is at 2 since a private file
    /// another user uploaded opens to a capability rather than to a role name (#886). Portability is
    /// at 4 since its two routes were removed, and its contents go through the config routes.
    /// </summary>
    [Fact]
    public void Portability_states_a_version_since_its_routes_were_removed()
    {
        IBarakoModule portability = new BarakoCMS.Portability.PortabilityModule();

        portability.HttpContractVersion.Should().Be(4);
    }

    [Fact]
    public void Kubernetes_states_a_version_for_the_one_route_it_serves()
    {
        IBarakoModule kubernetes = new BarakoCMS.Kubernetes.KubernetesModule();

        kubernetes.HttpContractVersion.Should().Be(1);
    }

    [Fact]
    public void Files_and_AI_each_state_their_version()
    {
        IBarakoModule[] modules =
        [
            new BarakoCMS.Files.FilesModule(),
            new BarakoCMS.AI.AiModule(),
        ];

        modules.Should().HaveCount(2);
        modules.Select(m => (m.Name, m.HttpContractVersion)).Should().Equal([("Files", 3), ("AI", 4)]);
    }

    [Fact]
    public void Every_discovered_module_that_maps_endpoints_states_a_version()
    {
        var builder = new BarakoModuleBuilder();
        builder.DiscoverFrom();

        // A module's own assembly is the one that holds its endpoint classes. The suite's probe
        // modules live in this assembly, the Testing package's FixtureModule exists only for tests
        // of core mechanisms, and ContractOnlyProbe is the suite's contract-only module (#972).
        // None is a product module, so all three are left out.
        var shipped = builder.Modules
            .Where(m => m.GetType().Assembly != typeof(ModuleHttpContractVersionTests).Assembly
                && m.GetType().Assembly != typeof(BarakoCMS.Testing.Fixture.FixtureModule).Assembly
                && m.GetType().Assembly != typeof(ContractOnlyProbe.ContractOnlyProbeModule).Assembly)
            .ToList();
        var withEndpoints = shipped.Where(m => MapsEndpoints(m.GetType().Assembly)).ToList();

        withEndpoints.Should().HaveCountGreaterThan(5, "discovery finds the first-party modules, so an empty list would prove nothing");
        withEndpoints.Where(m => m.HttpContractVersion == 0).Select(m => m.Name).Should().BeEmpty(
            "a module that serves endpoints states its HTTP contract version, so a reader can tell it from one that serves nothing (#902)");
    }

    private static bool MapsEndpoints(System.Reflection.Assembly assembly) =>
        assembly.GetTypes().Any(t => t is { IsAbstract: false, IsClass: true }
            && typeof(FastEndpoints.BaseEndpoint).IsAssignableFrom(t));
}
