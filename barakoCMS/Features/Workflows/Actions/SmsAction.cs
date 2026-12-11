using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action plugin for sending SMS messages.
/// </summary>
[WorkflowActionMetadata(
    Description = "Send SMS text messages",
    Group = WorkflowActionGroup.Comms,
    RequiredParameters = new[] { "To", "Message" },
    ExampleJson = @"{""Type"":""SMS"",""Parameters"":{""To"":""+1234567890"",""Message"":""Content {{id}} needs review""}}"
)]
internal class SmsAction : IWorkflowAction
{
    private readonly ISmsService _smsService;
    private readonly ILogger<SmsAction> _logger;

    /// <summary>
    /// Creates a new SmsAction.
    /// </summary>
    public SmsAction(ISmsService smsService, ILogger<SmsAction> logger)
    {
        _smsService = smsService;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Type => "SMS";

    // The SMS service is the capturing one in a test run.
    public bool SafeInConfigTest => true;

    /// <inheritdoc />
    /// <remarks>
    /// The mock provider sends nothing and never throws, so before this the action reported success
    /// for a message nobody received (#569). It is a configuration problem rather than a transient
    /// one, so it is a <see cref="WorkflowActionResult.PermanentFailure"/>: retrying does not help
    /// until a real <see cref="ISmsService"/> is registered.
    /// </remarks>
    public async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct)
    {
        var to = parameters.GetValueOrDefault("To", "+1234567890");
        var message = parameters.GetValueOrDefault("Message", $"Workflow triggered for content {content.Id}.");

        try
        {
            await _smsService.SendSmsAsync(to, message, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The exception type, not its message: a provider's own message routinely names the
            // number it was sending to, which is personal data and does not belong in a run record.
            _logger.LogWarning("SMS send failed ({Exception}).", ex.GetType().Name);
            // Thrown on, not returned as a failure: ISmsService has no way to say a message never
            // left, the provider may have taken it, and no key makes a second send safe. The runner
            // records this as unknown and does not retry it.
            throw SendOutcomeUnknownException.After("SMS", ex.GetType().Name);
        }

        if (SmsProvider.IsMock(_smsService))
        {
            return WorkflowActionResult.PermanentFailure(
                "No SMS provider is configured, so nothing was sent. Register a real ISmsService and restart.");
        }

        return WorkflowActionResult.Success();
    }
}


/// <summary>Whether the registered SMS provider actually delivers anything.</summary>
internal static class SmsProvider
{
    /// <summary>
    /// True for core's own default, which sends nothing. A scratch scope's capturing service counts when it stands in
    /// for that default, so a test run reads a host with no provider as the host does.
    /// </summary>
    internal static bool IsMock(ISmsService sms) =>
        sms is MockSmsService or barakoCMS.Infrastructure.Capture.IStandsInForDefault { StandsInForDefault: true };
}
