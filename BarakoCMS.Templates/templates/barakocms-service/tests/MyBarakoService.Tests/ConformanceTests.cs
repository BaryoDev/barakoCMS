using BarakoCMS.Service.Conformance;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

/// <summary>
/// The conformance pack run against this service as it starts: real routing, real options, and a fake
/// barakoCMS on a loopback port for the write back. Each check is its own row, so a failure names the
/// rule the service broke. If you change the handler, the processor or the options, these are the tests
/// that say whether the service still behaves the way barakoCMS needs it to.
/// </summary>
public class ConformanceTests
{
    public static TheoryData<string> CheckIds()
    {
        var data = new TheoryData<string>();
        foreach (var id in ServiceConformance.CheckIds)
        {
            data.Add(id);
        }

        return data;
    }

    private sealed class ServiceFactory(Uri barako, int rememberHours = 24) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("BarakoService:Secret", Rig.Secret);
            builder.UseSetting("BarakoService:Tenant", "default");
            builder.UseSetting("BarakoService:ApiKey", Rig.ApiKey);
            builder.UseSetting("BarakoService:BarakoUrl", barako.ToString());
            builder.UseSetting("BarakoService:RememberHours", rememberHours.ToString());

            // Well under the attempt timeout below, as the README asks, so a slow write is answered in time
            // with room to spare on a busy machine.
            builder.UseSetting("BarakoService:WriteTimeoutSeconds", "3");
        }
    }

    private static ConformanceOptions OptionsFor(FakeBarako sink) => new()
    {
        Secret = Rig.Secret,
        Tenant = "default",
        MessageType = PayComputeHandler.MessageType,
        Payload = { ["entryId"] = "e-1", ["hours"] = "10", ["rate"] = "100" },
        Sink = sink,
        AttemptTimeout = TimeSpan.FromSeconds(8),
    };

    [Theory]
    [MemberData(nameof(CheckIds))]
    public async Task The_service_keeps_the_rule(string id)
    {
        await using var sink = await FakeBarako.StartAsync();
        using var factory = new ServiceFactory(sink.Url);
        using var client = factory.CreateClient();

        var report = await ServiceConformance.RunAsync(client, OptionsFor(sink), [id], TestContext.Current.CancellationToken);

        // One row per check. If an id is ever skipped in the options, this row has nothing that passed
        // and AssertPassed throws, so a skip cannot show here as a green row. Take the id out of CheckIds.
        Assert.Single(report.Results);
        report.AssertPassed();
    }

    // RememberHours of 0 makes SeenMessages forget a finished message id at once, which is a service
    // that ignores duplicates. The pack has to notice, and notice only that.
    [Fact]
    public async Task A_service_that_forgets_a_handled_id_at_once_fails_the_duplicate_check_and_no_other()
    {
        await using var sink = await FakeBarako.StartAsync();
        using var factory = new ServiceFactory(sink.Url, rememberHours: 0);
        using var client = factory.CreateClient();

        var report = await ServiceConformance.RunAsync(client, OptionsFor(sink), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ServiceConformance.CheckIds.Count, report.Results.Count);
        var failed = report.Results.Where(r => !r.Passed).Select(r => r.Id).ToArray();
        Assert.Equal(new[] { "duplicate-handled-once" }, failed);
    }
}
