namespace barakoCMS.Features.Workflows.Decisions.Answer;

internal sealed class Request
{
    /// <summary>The task the decision made, from the route.</summary>
    public Guid TaskId { get; set; }

    /// <summary>The id of the option chosen, one of the ids the decision lists.</summary>
    public string Option { get; set; } = string.Empty;
}

internal sealed class Response
{
    public Guid TaskId { get; set; }

    /// <summary>The option the decision recorded.</summary>
    public string Option { get; set; } = string.Empty;
}
