namespace barakoCMS.Features.Workflows.Decisions;

/// <summary>
/// What a save refuses in the parameters of a Decision step, as parameter names and sentences. The
/// step checks the same things again when it runs, with the placeholders filled.
/// </summary>
internal static class DecisionRules
{
    /// <summary>The problems with the parameters, each with the parameter it is about. Empty when they are sound.</summary>
    public static List<(string Parameter, string Message)> Problems(IReadOnlyDictionary<string, string> parameters)
    {
        var problems = new List<(string, string)>();

        string? Text(string name) => parameters.GetValueOrDefault(name);

        if (Text("Timeout") is { } timeout && !string.IsNullOrWhiteSpace(timeout)
            && !WorkflowWaitLimits.TryParseTimeout(timeout, out _, out var timeoutProblem))
        {
            problems.Add(("Timeout", timeoutProblem!));
        }

        if (Text("Title") is { } title && !title.Contains("{{", StringComparison.Ordinal) && title.Trim().Length > DecisionOptions.MaxTitleLength)
        {
            problems.Add(("Title", $"Title is at most {DecisionOptions.MaxTitleLength} characters."));
        }

        AssigneeProblems(parameters, problems);

        var parsed = false;
        List<DecisionOption> options = [];
        if (Text(DecisionOptions.Parameter) is { } json && !string.IsNullOrWhiteSpace(json))
        {
            parsed = DecisionOptions.TryParse(json, out options, out var optionsProblem);
            if (!parsed) problems.Add((DecisionOptions.Parameter, optionsProblem!));
        }

        if (parsed)
        {
            foreach (var name in parameters.Keys.Where(BranchParameters.IsOption))
            {
                var id = name[BranchParameters.OptionPrefix.Length..];
                if (!name.StartsWith(BranchParameters.OptionPrefix, StringComparison.Ordinal) || !options.Any(o => o.Id == id))
                {
                    problems.Add((name, $"A branch is written {BranchParameters.OptionPrefix}<id> and the id is one of the options, so this one never runs."));
                }
            }
        }

        return problems;
    }

    /// <summary>
    /// Whether the step reads this parameter as written. The two assignees are, so a placeholder in one
    /// is seen as a placeholder and refused, and never filled in from the entry.
    /// </summary>
    public static bool IsReadRawByTheStep(string parameter) =>
        parameter.Equals(DecisionOptions.Parameter, StringComparison.OrdinalIgnoreCase)
        || parameter.Equals(DecisionAssigneeNames.User, StringComparison.OrdinalIgnoreCase)
        || parameter.Equals(DecisionAssigneeNames.Role, StringComparison.OrdinalIgnoreCase);

    private static void AssigneeProblems(IReadOnlyDictionary<string, string> parameters, List<(string, string)> problems)
    {
        var user = parameters.GetValueOrDefault(DecisionAssigneeNames.User);
        var role = parameters.GetValueOrDefault(DecisionAssigneeNames.Role);
        var hasUser = !string.IsNullOrWhiteSpace(user);
        var hasRole = !string.IsNullOrWhiteSpace(role);

        if (hasUser == hasRole)
        {
            problems.Add((DecisionAssigneeNames.User, $"Name exactly one of {DecisionAssigneeNames.User} and {DecisionAssigneeNames.Role}."));
            return;
        }

        // A placeholder would let whoever writes the entry the workflow reads name who approves it.
        if (hasUser && !Guid.TryParse(user!.Trim(), out _))
        {
            problems.Add((DecisionAssigneeNames.User, $"{DecisionAssigneeNames.User} is a user id, written out. A placeholder is refused, since whoever wrote the entry could then name who decides."));
        }

        if (hasRole && (role!.Contains("{{", StringComparison.Ordinal) || role.Trim().Length > DecisionOptions.MaxRoleLength))
        {
            problems.Add((DecisionAssigneeNames.Role, $"{DecisionAssigneeNames.Role} is a role name of at most {DecisionOptions.MaxRoleLength} characters, not a placeholder."));
        }
    }
}

/// <summary>The names of the assignee parameters.</summary>
internal static class DecisionAssigneeNames
{
    public const string User = "AssigneeUser";
    public const string Role = "AssigneeRole";
}
