using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Workflow.Data;
using Workflow.Workflow.Infrastructure.Seed;
using Workflow.Workflow.Models;
using Workflow.Workflow.Schema;

namespace Workflow.Workflow.Versioning;

/// <summary>
/// Activity identity is fixed once published. Code and configuration key on the activity's EFFECTIVE name —
/// <c>properties.activityName</c> when it is a non-empty string, otherwise the activity id (the runtime fallback
/// of Task, Approval and FanOut: task names, process-pipeline configs, appraisal-creation trigger, round-robin) —
/// so a draft may not change it for an activity id that exists in any non-draft version. The display
/// <c>name</c> stays free.
/// </summary>
public interface IActivityNameLock
{
    /// <summary>
    /// activityId -> effective name as of the latest non-draft (Published/Deprecated/Archived) version that
    /// contains the activity. Every id of every non-draft version is locked, named or not.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetLockedNamesAsync(Guid definitionId, CancellationToken cancellationToken = default);
}

public sealed class ActivityNameLock(WorkflowDbContext dbContext) : IActivityNameLock
{
    /// <summary>
    /// A MISSING <c>activityName</c> -> the activity id; otherwise its value, as the runtime reads it. The validator
    /// (<c>ActivityNameInvalid</c>) rejects present-but-null, empty and non-string values, so the two can never
    /// disagree on a schema that passes validation.
    /// </summary>
    public static string EffectiveName(ActivityDefinition activity)
    {
        if (activity.Properties is null || !activity.Properties.TryGetValue("activityName", out var raw))
            return activity.Id;

        return raw switch
        {
            null => string.Empty,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
            JsonElement je => je.GetRawText(),
            var other => other.ToString() ?? string.Empty
        };
    }

    /// <summary>True when <c>activityName</c> is present but null, empty/whitespace or not a string.</summary>
    public static bool HasInvalidActivityName(ActivityDefinition activity) =>
        activity.Properties is not null && activity.Properties.TryGetValue("activityName", out var raw) &&
        string.IsNullOrWhiteSpace(raw switch
        {
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            string s => s,
            _ => null
        });

    public async Task<IReadOnlyDictionary<string, string>> GetLockedNamesAsync(
        Guid definitionId, CancellationToken cancellationToken = default)
    {
        var schemas = await dbContext.WorkflowDefinitionVersions.AsNoTracking()
            .Where(v => v.DefinitionId == definitionId && v.Status != VersionStatus.Draft)
            .OrderBy(v => v.Version)
            .Select(v => v.JsonSchema)
            .ToListAsync(cancellationToken);

        var locked = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var json in schemas) // ascending: a later version's name wins
        {
            if (string.IsNullOrWhiteSpace(json)) continue;

            WorkflowSchema? schema;
            try
            {
                // Same options as the runtime loader (case-insensitive, camelCase), so both read the same names.
                schema = JsonSerializer.Deserialize<WorkflowSchema>(json, WorkflowDefinitionSeedHelper.EngineJsonOptions);
            }
            catch (JsonException)
            {
                continue; // An unreadable stored version cannot lock anything.
            }

            foreach (var activity in schema?.Activities ?? [])
            {
                if (activity is null || string.IsNullOrEmpty(activity.Id)) continue;

                // A name the validator would now reject cannot be kept (it would deadlock publishing): don't lock it.
                if (HasInvalidActivityName(activity)) locked.Remove(activity.Id);
                else locked[activity.Id] = EffectiveName(activity);
            }
        }

        return locked;
    }

    /// <summary>One <see cref="WorkflowValidationCodes.ActivityNameLocked"/> error per activity whose effective name moved.</summary>
    public static List<WorkflowValidationError> Violations(WorkflowSchema schema, IReadOnlyDictionary<string, string> locked)
    {
        var errors = new List<WorkflowValidationError>();
        if (locked.Count == 0 || schema?.Activities is null) return errors;

        foreach (var activity in schema.Activities.Where(a => a?.Id is not null && locked.ContainsKey(a.Id)))
        {
            var effective = EffectiveName(activity);
            if (!string.Equals(effective, locked[activity.Id], StringComparison.Ordinal))
                errors.Add(new WorkflowValidationError(WorkflowValidationCodes.ActivityNameLocked,
                    $"activityName of '{activity.Id}' is used by running configuration and cannot change (was '{locked[activity.Id]}')",
                    activity.Id));
        }

        return errors;
    }
}
