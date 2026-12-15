namespace barakoCMS.Modules;

/// <summary>
/// Lets a module add a kind of expected outcome and a kind of <c>when</c> event to the test cases of a configuration.
/// Keys must start with the module name and a dot, for example <c>Shop.invoiceSent</c>.
/// </summary>
/// <remarks>
/// A kind is an instance, made by the module when it configures, so it takes no service from the host: nothing a kind
/// holds can reach a tenant or a sender. It runs only when a test case runs, in the scratch tenant of the run.
/// </remarks>
public interface IModuleConfigTests
{
    /// <summary>Adds a kind of expected outcome. A case writes it as a key of <c>expect</c>.</summary>
    /// <param name="key">The key a case writes, for example <c>Shop.invoiceSent</c>.</param>
    /// <param name="kind">Checks the value a case gives and judges it against what the run did.</param>
    void AddExpectation(string key, IConfigTestExpectation kind);

    /// <summary>Adds a kind of event. A case writes its name in <c>when.event</c>, with the kind's own fields beside it.</summary>
    /// <param name="name">The name a case writes in <c>when.event</c>, for example <c>Shop.closeDay</c>.</param>
    /// <param name="kind">Checks the fields a case gives and raises the event in the scratch tenant.</param>
    void AddEvent(string name, IConfigTestEvent kind);
}
