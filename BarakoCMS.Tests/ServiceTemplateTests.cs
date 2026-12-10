using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using barakoCMS.Features.Workflows.Actions;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// What the service template promises about the barakoCMS it runs against and the signature it
/// verifies. The generated service is built and tested by <c>scripts/check-module-template.sh</c>,
/// which CI runs; these tests hold the two things that script cannot see from the outside: that the
/// verifier in the template agrees with the signer in this checkout, and that the version follows core.
/// </summary>
public class ServiceTemplateTests
{
    // The template's tests pin this value, computed with Python's hmac module from the recipe in
    // docs/webhooks.md. The signer in core has to produce it too, or a service generated from the
    // template would refuse what core sends.
    private const string Secret = "whsec_test_not_a_real_secret";
    private const string Vector = "sha256=2c9e20bf2a050d7415aa8932b565676f1269c91620a1b47c6699ef030f23a539";

    private static string TemplateDir() =>
        Path.Combine(RepoPaths.Root, "BarakoCMS.Templates", "templates", "barakocms-service");

    private static string TemplateSource(string relative) => File.ReadAllText(Path.Combine(TemplateDir(), relative));

    private static string ProjectVersion(string project) =>
        XDocument.Load(Path.Combine(RepoPaths.Root, project, $"{project}.csproj"))
            .Descendants("Version").Single().Value;

    [Fact]
    public void The_template_defaults_to_the_core_version_in_this_checkout()
    {
        // The generated compose.yml runs the barakoCMS release the template shipped beside.
        // Bumping core's <Version> is the release switch, and this is what makes the template follow
        // it rather than keep pointing a new service at the previous release.
        using var doc = JsonDocument.Parse(TemplateSource(Path.Combine(".template.config", "template.json")));
        var version = doc.RootElement.GetProperty("symbols").GetProperty("BarakoCMSVersion").GetProperty("defaultValue").GetString();

        version.Should().Be(ProjectVersion("barakoCMS"));
    }

    [Fact]
    public void The_template_defaults_to_the_conformance_pack_version_in_this_checkout()
    {
        // The generated tests run the pack, which is versioned on its own. Releasing the pack at a new
        // number without moving this default leaves new services on the old pack.
        using var doc = JsonDocument.Parse(TemplateSource(Path.Combine(".template.config", "template.json")));
        var version = doc.RootElement.GetProperty("symbols").GetProperty("ConformanceVersion").GetProperty("defaultValue").GetString();

        version.Should().Be(ProjectVersion("BarakoCMS.Service.Conformance"));
        TemplateSource("Directory.Packages.props").Should().Contain("Version=\"CONFORMANCE_VERSION\"");
        TemplateSource(Path.Combine("tests", "MyBarakoService.Tests", "MyBarakoService.Tests.csproj"))
            .Should().Contain("<PackageReference Include=\"BarakoCMS.Service.Conformance\" />");
    }

    [Fact]
    public void The_compose_file_takes_its_barakoCMS_release_from_that_symbol()
    {
        TemplateSource("compose.yml").Should().Contain("image: ghcr.io/baryodev/barako-cms:BARAKOCMS_VERSION");
    }

    [Fact]
    public void Core_signs_the_value_the_templates_tests_expect()
    {
        // Same secret, timestamp and body as DeliveryVerifierTests in the template.
        var signature = WebhookSigning.Sign(Secret, 1_700_000_000, Encoding.UTF8.GetBytes("""{"messageId":"x"}"""));

        signature.Should().Be(Vector);
        TemplateSource(Path.Combine("tests", "MyBarakoService.Tests", "DeliveryVerifierTests.cs"))
            .Should().Contain(Vector, "the template's test has to pin the value core produces");
    }

    [Fact]
    public void The_verifier_reads_the_headers_core_sends()
    {
        var source = TemplateSource(Path.Combine("src", "MyBarakoService", "DeliveryVerifier.cs"));

        source.Should().Contain($"SignatureHeader = \"{WebhookSigning.SignatureHeader}\"");
        source.Should().Contain($"TimestampHeader = \"{WebhookSigning.TimestampHeader}\"");
        source.Should().Contain($"DeliveryHeader = \"{WebhookSigning.DeliveryHeader}\"");
    }

    [Fact]
    public void The_template_ships_no_secret_value()
    {
        // A default that works would be a secret in a public repository. The settings file names no
        // secret or key, and compose refuses to start without the secret.
        var settings = TemplateSource(Path.Combine("src", "MyBarakoService", "appsettings.json"));
        settings.Should().NotContainEquivalentOf("\"Secret\"");
        settings.Should().NotContainEquivalentOf("\"ApiKey\"");

        var compose = TemplateSource("compose.yml");
        compose.Should().Contain("${BARAKO_SERVICE_SECRET:?");
        compose.Should().Contain("${DB_PASSWORD:?");
        compose.Should().Contain("${JWT_SECRET:?");
    }

    [Fact]
    public void The_compose_file_marks_what_is_local_only_and_turns_off_what_Development_turns_on()
    {
        var compose = TemplateSource("compose.yml");

        // The setting names are the ones the host reads: Swagger:Enabled (ServiceCollectionExtensions)
        // and Seed:DemoContent (DataSeeder.SeedsDemoContent). Both default to on in Development.
        compose.Should().Contain("- Swagger__Enabled=false");
        compose.Should().Contain("- Seed__DemoContent=false");
        compose.Should().Contain("LOCAL ONLY, do not copy this to production. Development");
        compose.Should().Contain("LOCAL ONLY, do not copy this to production: a signed body over http");
        compose.Should().Contain("BarakoService__Tenant=");
    }

    [Fact]
    public void Dependabot_watches_the_service_templates_dockerfile_and_compose_file()
    {
        var config = File.ReadAllText(Path.Combine(RepoPaths.Root, ".github", "dependabot.yml"));

        // Once for the docker ecosystem and once for docker-compose.
        config.Split("\"/BarakoCMS.Templates/templates/barakocms-service\"").Length.Should().Be(3);
    }
}
