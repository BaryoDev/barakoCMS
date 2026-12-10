namespace barakoCMS.Features.Workflows;

/// <summary>
/// Which action types carry branches of child actions, and which of their parameters hold one.
/// </summary>
/// <remarks>
/// Saving, signing, reading, the rights check and the parameter resolver each walk a step's branches.
/// They ask here, so a new type with branches is added in one place and no walker is left reading
/// fewer branches than the action runs.
///
/// Two questions are kept apart. <see cref="IsBranch"/> is exact: the parameter the action itself runs
/// as a branch, which the resolver leaves to the action and the placeholder warnings read around.
/// <see cref="IsWalked"/> is the wider one the safety walks use (credentials, unknown types, a Wait
/// inside, rights): any branch name of a type that carries branches, so a branch parameter that the
/// action would ignore is still read as one.
/// </remarks>
internal static class BranchParameters
{
    public const string Then = "ThenActions";
    public const string Else = "ElseActions";
    public const string OnTimeout = "OnTimeout";

    /// <summary>
    /// A Decision holds one branch per option, in a parameter named <c>Branch.</c> and the option's id.
    /// </summary>
    public const string OptionPrefix = "Branch.";

    private static readonly string[] Names = [Then, Else, OnTimeout];

    /// <summary>Whether the action type carries branches of child actions at all, in any casing.</summary>
    public static bool Carries(string? type) =>
        string.Equals(type, "Conditional", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "Wait", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "Decision", StringComparison.OrdinalIgnoreCase)
        || Callbacks.CallbackAttempts.ResumingTypes.Any(resuming => string.Equals(resuming, type, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the parameter is a branch the action type runs: ThenActions and ElseActions of a
    /// Conditional, OnTimeout of a Wait, a Request or a Webhook, OnTimeout and one per option of a Decision.
    /// </summary>
    public static bool IsBranch(string? type, string name) =>
        (type == "Conditional" && (Same(name, Then) || Same(name, Else)))
        || ((type == "Wait" || Callbacks.CallbackAttempts.CanResumeOnCallback(type)) && Same(name, OnTimeout))
        || (type == "Decision" && (Same(name, OnTimeout) || IsOption(name)));

    /// <summary>Whether the safety walks read the parameter as a branch of this type, in any casing of both.</summary>
    public static bool IsWalked(string? type, string name) =>
        Carries(type) && (Names.Contains(name, StringComparer.OrdinalIgnoreCase)
            || (string.Equals(type, "Decision", StringComparison.OrdinalIgnoreCase) && IsOption(name)));

    /// <summary>Whether the name is the branch of a Decision option, in any casing of the prefix.</summary>
    public static bool IsOption(string name) =>
        name.Length > OptionPrefix.Length && name.StartsWith(OptionPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool Same(string name, string branch) => name.Equals(branch, StringComparison.OrdinalIgnoreCase);
}
