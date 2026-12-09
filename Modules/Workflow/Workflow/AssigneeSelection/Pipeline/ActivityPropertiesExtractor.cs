using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Workflow.AssigneeSelection.Pipeline;

/// <summary>
/// Shared helper that extracts the properties and assignmentRules for a specific
/// activity from a workflow schema JSON.
/// Centralised here to avoid duplication between GetEligibleAssigneesQueryHandler
/// and ReassignTaskCommandHandler.
/// </summary>
public static class ActivityPropertiesExtractor
{
    /// <summary>
    /// Parses <paramref name="schemaJson"/> — the <c>JsonSchema</c> of the version pinned on the
    /// instance (<c>WorkflowInstance.WorkflowDefinitionVersionId</c>), never the header row's
    /// <c>JsonDefinition</c>, which publish rewrites — and returns properties for the requested activity.
    /// Returns an empty dictionary when the schema is absent, the activity is not found,
    /// or JSON parsing fails. Parse failures are logged at Warning level when a logger is supplied.
    /// </summary>
    public static Dictionary<string, object> Extract(
        string? schemaJson,
        string activityId,
        ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(schemaJson))
            return new Dictionary<string, object>();

        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("workflowSchema", out var wrapped))
                root = wrapped;

            if (!root.TryGetProperty("activities", out var activities) ||
                activities.ValueKind != JsonValueKind.Array)
                return new Dictionary<string, object>();

            foreach (var activity in activities.EnumerateArray())
            {
                if (activity.TryGetProperty("id", out var idProp) && idProp.GetString() == activityId)
                {
                    var props = new Dictionary<string, object>();

                    if (activity.TryGetProperty("properties", out var propElement))
                    {
                        foreach (var p in propElement.EnumerateObject())
                            props[p.Name] = p.Value.Clone();
                    }

                    if (activity.TryGetProperty("assignmentRules", out var rulesElement))
                        props["assignmentRules"] = rulesElement.Clone();

                    return props;
                }
            }
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex,
                "Failed to parse workflow schema JSON for ActivityId {ActivityId}", activityId);
        }

        return new Dictionary<string, object>();
    }
}
