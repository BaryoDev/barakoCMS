using System.Text.Json.Nodes;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Security;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>
/// What a tenant export takes out of a stored document that a dropped property name cannot reach: values
/// inside a dictionary, a list of steps or a branch kept as text. Each takes the parsed document, edits it in
/// place and answers the labels of what it changed, one label once per document, for the manifest's counts.
/// </summary>
/// <remarks>
/// The rule is the one the configuration export applies to workflows: a credential-named parameter is not
/// written, at any depth of a branch, and a branch that cannot be read is left out
/// (<see cref="WebhookSigning.WithoutSecretOrFlags"/>). Here the name of a top level parameter stays with an
/// empty value, so the target knows what to enter again. A protected value is never written either: ciphertext
/// under this host's key ring is of no use to the recipient and is still key material.
/// </remarks>
internal static class TenantExportRedactors
{
    public static readonly JsonNodeOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    /// <summary>A workflow definition: the credentials of its steps, of their branches and of their compensations.</summary>
    public static IReadOnlyCollection<string> WorkflowDefinition(JsonObject workflow)
    {
        var changed = new HashSet<string>();
        foreach (var action in ObjectsIn(workflow["Actions"]))
        {
            Parameters(action, "Type", "Parameters", "Actions.Parameters", changed);
            if (action["Compensate"] is JsonObject compensate)
            {
                Parameters(compensate, "Type", "Parameters", "Actions.Compensate.Parameters", changed);
            }
        }

        return changed;
    }

    /// <summary>A run: what each step was called with and captured, a callback wait and its keys, and the baseline of a wait and the time a link wait took its answer.</summary>
    public static IReadOnlyCollection<string> WorkflowRun(JsonObject run)
    {
        var changed = new HashSet<string>();
        foreach (var field in new[] { "ParkedKey", "UsedCallbackKey" })
        {
            if (run[field] is not null)
            {
                run[field] = null;
                changed.Add(field);
            }
        }

        foreach (var attempt in ObjectsIn(run["Actions"]))
        {
            Parameters(attempt, "ActionType", "Parameters", "Actions.Parameters", changed);
            if (attempt["Compensate"] is JsonObject compensate)
            {
                Parameters(compensate, "Type", "Parameters", "Actions.Compensate.Parameters", changed);
            }

            BlankCredentials(attempt["Outputs"] as JsonObject, "Actions.Outputs", changed);
            if (attempt["Wait"] is JsonObject wait)
            {
                BlankCredentials(wait["Received"] as JsonObject, "Actions.Wait.Received", changed);
                foreach (var field in new[] { "Key", "Nonce", "Baseline", "AnsweredAt" })
                {
                    if (wait[field] is not null)
                    {
                        wait[field] = null;
                        changed.Add($"Actions.Wait.{field}");
                    }
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// A run log. One written before logs were redacted (<c>Redacted</c> not true) keeps nothing of what a step was
    /// called with or answered, because nothing has checked it.
    /// </summary>
    public static IReadOnlyCollection<string> WorkflowExecutionLog(JsonObject log)
    {
        var changed = new HashSet<string>();
        var checkedAlready = log["Redacted"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
        foreach (var action in ObjectsIn(log["Actions"]))
        {
            if (!checkedAlready)
            {
                if (action["ResolvedParameters"] is JsonObject { Count: > 0 } resolved)
                {
                    resolved.Clear();
                    changed.Add("Actions.ResolvedParameters (not yet redacted)");
                }

                if (action["ErrorMessage"] is not null)
                {
                    action["ErrorMessage"] = null;
                    changed.Add("Actions.ErrorMessage (not yet redacted)");
                }

                continue;
            }

            BlankCredentials(action["ResolvedParameters"] as JsonObject, "Actions.ResolvedParameters", changed);
        }

        return changed;
    }

    /// <summary>A request: the value of a header that carries a credential, whatever the template says.</summary>
    public static IReadOnlyCollection<string> RequestDefinition(JsonObject request)
    {
        var changed = new HashSet<string>();
        if (request["HeaderTemplates"] is JsonObject headers)
        {
            foreach (var name in headers.Select(h => h.Key).Where(ConnectorDeliveryRedaction.IsCredentialHeader).ToList())
            {
                if (!string.IsNullOrEmpty(headers[name]?.ToString()))
                {
                    headers[name] = string.Empty;
                    changed.Add("HeaderTemplates (credential header)");
                }
            }
        }

        return changed;
    }

    /// <summary>A connector: a setting whose name reads as a credential. The secrets are separate rows and are never written.</summary>
    public static IReadOnlyCollection<string> Connector(JsonObject connector)
    {
        var changed = new HashSet<string>();
        BlankCredentials(connector["Settings"] as JsonObject, "Settings", changed);
        return changed;
    }

    /// <summary>Tenant settings: a plain value whose name reads as a credential. The protected values are dropped by name.</summary>
    public static IReadOnlyCollection<string> TenantSettings(JsonObject settings)
    {
        var changed = new HashSet<string>();
        BlankCredentials(settings["Values"] as JsonObject, "Values", changed);
        return changed;
    }

    /// <summary>
    /// A step's parameters through the configuration export's rule. A top level credential keeps its name with
    /// an empty value. A branch is rewritten without the credentials of its children, or removed when it cannot be read.
    /// </summary>
    private static void Parameters(JsonObject owner, string typeName, string parametersName, string label, HashSet<string> changed)
    {
        if (owner[parametersName] is not JsonObject parameters)
        {
            return;
        }

        var type = owner[typeName]?.ToString();
        var before = parameters.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty);
        var after = WebhookSigning.WithoutSecretOrFlags(type, before, out var unreadable);

        foreach (var (name, value) in before)
        {
            if (!after.TryGetValue(name, out var kept))
            {
                if (WebhookSigning.IsSensitiveParameterName(name))
                {
                    if (value.Length > 0)
                    {
                        changed.Add($"{label} (credential)");
                    }

                    parameters[name] = string.Empty;
                }
                else
                {
                    parameters.Remove(name);
                    changed.Add($"{label} (branch that cannot be read)");
                }

                continue;
            }

            if (!string.Equals(kept, value, StringComparison.Ordinal))
            {
                parameters[name] = kept;
                changed.Add($"{label} (credential in a branch)");
            }
        }

        if (unreadable.Count > 0)
        {
            changed.Add($"{label} (branch that cannot be read)");
        }
    }

    private static void BlankCredentials(JsonObject? values, string label, HashSet<string> changed)
    {
        if (values is null)
        {
            return;
        }

        foreach (var name in values.Select(v => v.Key).Where(CredentialNames.IsCredential).ToList())
        {
            if (!string.IsNullOrEmpty(values[name]?.ToString()))
            {
                values[name] = string.Empty;
                changed.Add($"{label} (credential)");
            }
        }
    }

    private static IEnumerable<JsonObject> ObjectsIn(JsonNode? array) =>
        array is JsonArray items ? items.OfType<JsonObject>() : [];
}
