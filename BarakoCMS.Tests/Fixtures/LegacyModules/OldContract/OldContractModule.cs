using Marten;
using barakoCMS.Modules;

namespace Barako.Fixture.OldContract;

// A module as a third party built it against BarakoCMS.Abstractions 5.10.0, before the contract
// stopped naming Marten. It states no ContractVersion and configures Marten in a plain method, so
// it loads on a 6.0 host and has that method never called.
public sealed class OldContractFixtureModule : IBarakoModule
{
    public string Name => "OldContractFixture";

    public void ConfigureMarten(StoreOptions options)
    {
    }
}
