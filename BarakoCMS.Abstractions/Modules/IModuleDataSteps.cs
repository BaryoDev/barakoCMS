namespace barakoCMS.Modules;

/// <summary>
/// Lets a module add a kind of data step to solution packages. A package header names the kind in a step of its
/// <c>dataSteps</c>, and an upgrade runs the step on the entries the tenant already holds. Keys must start with the
/// module name and a dot, for example <c>Shop.normalizePhone</c>.
/// </summary>
/// <remarks>
/// A kind is an instance, made by the module when it configures, so it takes no service from the host: nothing a kind
/// holds can reach a tenant, a store or a sender. It runs only inside the upgrade's own transaction, in the tenant that
/// is upgrading.
/// </remarks>
public interface IModuleDataSteps
{
    /// <summary>Adds a kind of data step.</summary>
    /// <param name="key">The key a step writes in <c>kind</c>, for example <c>Shop.normalizePhone</c>.</param>
    /// <param name="kind">Checks the values of a step and rewrites one entry for it.</param>
    void AddKind(string key, IDataStepKind kind);
}
