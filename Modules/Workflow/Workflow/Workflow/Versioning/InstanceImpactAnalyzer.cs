using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Workflow.Workflow.Schema;
using DomainBreakingChange = Workflow.Workflow.Models.BreakingChange;

namespace Workflow.Workflow.Versioning;

public enum InstanceImpactClassification
{
    Safe,
    Unsafe
}

/// <summary>
/// The only facts impact analysis needs about an in-flight instance. Projected straight from SQL
/// (no Variables JSON, no tracked entities) because one version can pin 100k+ Suspended instances.
/// Safe/Unsafe depends only on where the instance is NOW (the old schema's forward reachability from its
/// current activity), so the full population is summarised as counts per activity and only a sample is
/// listed per instance.
/// </summary>
public record InstanceImpactInput(Guid Id, string CurrentActivityId, DateTime StartedOn);

/// <summary>How many in-flight instances currently wait at <paramref name="CurrentActivityId"/>.</summary>
public record ActivityInstanceCount(string CurrentActivityId, int Count);

public record InstanceClassification(
    Guid InstanceId,
    string CurrentActivityId,
    DateTime StartedOn,
    InstanceImpactClassification Classification);

/// <param name="PreviousPublishedVersionId">The currently Published version the draft was diffed against
/// (the one whose instances are counted here); null on a first publish.</param>
public record PublishImpactReport(
    IReadOnlyList<DomainBreakingChange> BreakingChanges,
    string BreakingChangeHash,
    int SafeCount,
    int UnsafeCount,
    IReadOnlyList<InstanceClassification> Sample,
    Guid? PreviousPublishedVersionId = null);

public interface IInstanceImpactAnalyzer
{
    /// <summary>
    /// Classifies in-flight instances as Safe or Unsafe relative to the old/new schema diff.
    /// Unsafe = the instance currently sits on, or can reach, an activity affected by a breaking change.
    /// Reachability follows every followed edge, including route-back loops to already-completed
    /// activities. <paramref name="countsByActivity"/> covers ALL instances (exact totals);
    /// <paramref name="sample"/> is the capped list shown to the operator.
    /// </summary>
    PublishImpactReport Analyze(
        IReadOnlyList<ActivityInstanceCount> countsByActivity,
        IReadOnlyList<InstanceImpactInput> sample,
        WorkflowSchema oldSchema,
        WorkflowSchema newSchema,
        IReadOnlyList<DomainBreakingChange> breakingChanges);

    /// <summary>
    /// Safe/Unsafe for each distinct activity id an instance can be waiting at, by the same rules as
    /// <see cref="Analyze"/>. Compute once per distinct activity, not once per instance.
    /// </summary>
    IReadOnlyDictionary<string, InstanceImpactClassification> ClassifyActivities(
        IEnumerable<string> activityIds,
        WorkflowSchema oldSchema,
        IReadOnlyList<DomainBreakingChange> breakingChanges);

    /// <summary>
    /// Computes the set of activity ids reachable from the given starting activity by BFS over transitions.
    /// Used by the migration handler to validate that a manual-remap target is reachable from start.
    /// </summary>
    HashSet<string> ComputeReachable(WorkflowSchema schema, string startActivityId);

    /// <summary>
    /// Canonical sha256 hash of the breaking-change list. Used as an optimistic concurrency token
    /// between the preview and confirm publish endpoints.
    /// </summary>
    string ComputeBreakingChangeHash(IReadOnlyList<DomainBreakingChange> changes);
}

public class InstanceImpactAnalyzer : IInstanceImpactAnalyzer
{
    public const int SampleLimit = 50;

    public PublishImpactReport Analyze(
        IReadOnlyList<ActivityInstanceCount> countsByActivity,
        IReadOnlyList<InstanceImpactInput> sample,
        WorkflowSchema oldSchema,
        WorkflowSchema newSchema,
        IReadOnlyList<DomainBreakingChange> breakingChanges)
    {
        if (countsByActivity is null) throw new ArgumentNullException(nameof(countsByActivity));
        if (sample is null) throw new ArgumentNullException(nameof(sample));
        if (oldSchema is null) throw new ArgumentNullException(nameof(oldSchema));
        if (newSchema is null) throw new ArgumentNullException(nameof(newSchema));
        if (breakingChanges is null) throw new ArgumentNullException(nameof(breakingChanges));

        var affectedIds = AffectedActivityIds(breakingChanges);

        // One classification per distinct current activity, however many instances wait there.
        var byActivity = new Dictionary<string, InstanceImpactClassification>();
        InstanceImpactClassification Classify(string activityId)
        {
            if (!byActivity.TryGetValue(activityId, out var classification))
                byActivity[activityId] = classification = ClassifyActivity(activityId, oldSchema, affectedIds);
            return classification;
        }

        var safe = 0;
        var unsafeCount = 0;
        foreach (var group in countsByActivity.GroupBy(c => c.CurrentActivityId ?? string.Empty))
        {
            var count = group.Sum(c => c.Count);
            if (Classify(group.Key) == InstanceImpactClassification.Safe) safe += count;
            else unsafeCount += count;
        }

        var sampleOut = sample
            .Take(SampleLimit)
            .Select(i => new InstanceClassification(i.Id, i.CurrentActivityId, i.StartedOn, Classify(i.CurrentActivityId ?? string.Empty)))
            .ToList();
        var hash = ComputeBreakingChangeHash(breakingChanges);

        return new PublishImpactReport(breakingChanges, hash, safe, unsafeCount, sampleOut);
    }

    private static HashSet<string> AffectedActivityIds(IReadOnlyList<DomainBreakingChange> breakingChanges)
    {
        var removedActivityIds = breakingChanges
            .Where(c => c.Type == "ActivityRemoved")
            .Select(c => c.AffectedComponent)
            .ToHashSet();

        var typeChangedActivityIds = breakingChanges
            .Where(c => c.Type == "PropertyChanged" &&
                        c.MigrationData.TryGetValue("PropertyName", out var p) &&
                        p is string ps && ps == "Type")
            .Select(c => c.MigrationData.TryGetValue("ActivityId", out var a) ? a?.ToString() ?? string.Empty : string.Empty)
            .Where(s => !string.IsNullOrEmpty(s))
            .ToHashSet();

        var requiredPropAddedActivityIds = breakingChanges
            .Where(c => c.Type == "PropertyChanged" &&
                        c.MigrationData.TryGetValue("PropertyName", out var p) &&
                        p is string ps && ps != "Type")
            .Select(c => c.MigrationData.TryGetValue("ActivityId", out var a) ? a?.ToString() ?? string.Empty : string.Empty)
            .Where(s => !string.IsNullOrEmpty(s))
            .ToHashSet();

        var transitionRemovedSourceIds = breakingChanges
            .Where(c => c.Type == "TransitionRemoved")
            .Select(c => c.AffectedComponent)
            .ToHashSet();

        var affectedIds = new HashSet<string>();
        affectedIds.UnionWith(removedActivityIds);
        affectedIds.UnionWith(typeChangedActivityIds);
        affectedIds.UnionWith(requiredPropAddedActivityIds);
        affectedIds.UnionWith(transitionRemovedSourceIds);

        return affectedIds;
    }

    private static InstanceImpactClassification ClassifyActivity(
        string currentActivityId,
        WorkflowSchema oldSchema,
        HashSet<string> affectedActivityIds)
    {
        if (affectedActivityIds.Count == 0)
            return InstanceImpactClassification.Safe;

        // Completed activities are NOT skipped: a route-back loop can send the instance straight back to one.
        var reachable = ComputeReachableInternal(oldSchema, currentActivityId);
        if (!string.IsNullOrEmpty(currentActivityId))
            reachable.Add(currentActivityId);

        return reachable.Any(affectedActivityIds.Contains)
            ? InstanceImpactClassification.Unsafe
            : InstanceImpactClassification.Safe;
    }

    public IReadOnlyDictionary<string, InstanceImpactClassification> ClassifyActivities(
        IEnumerable<string> activityIds,
        WorkflowSchema oldSchema,
        IReadOnlyList<DomainBreakingChange> breakingChanges)
    {
        var affected = AffectedActivityIds(breakingChanges);
        // A null id (an instance row with no current activity) is keyed as "", same as Analyze does.
        return activityIds.Select(id => id ?? string.Empty).Distinct()
            .ToDictionary(id => id, id => ClassifyActivity(id, oldSchema, affected));
    }

    public HashSet<string> ComputeReachable(WorkflowSchema schema, string startActivityId)
        => ComputeReachableInternal(schema, startActivityId);

    private static HashSet<string> ComputeReachableInternal(
        WorkflowSchema schema,
        string startActivityId)
    {
        var visited = new HashSet<string>();
        if (string.IsNullOrEmpty(startActivityId)) return visited;

        // Only edges the engine can follow (Exception/Timeout edges are never taken).
        var transitionsBySource = schema.Transitions
            .Where(t => t.IsFollowed())
            .GroupBy(t => t.From)
            .ToDictionary(g => g.Key, g => g.Select(t => t.To).ToList());

        var queue = new Queue<string>();
        queue.Enqueue(startActivityId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current)) continue;

            if (!transitionsBySource.TryGetValue(current, out var nexts)) continue;
            foreach (var next in nexts)
            {
                if (visited.Contains(next)) continue;
                queue.Enqueue(next);
            }
        }

        return visited;
    }

    public string ComputeBreakingChangeHash(IReadOnlyList<DomainBreakingChange> changes)
    {
        if (changes.Count == 0) return string.Empty;

        // Canonicalize: sort by Type then AffectedComponent, emit minimal json.
        var ordered = changes
            .OrderBy(c => c.Type, StringComparer.Ordinal)
            .ThenBy(c => c.AffectedComponent, StringComparer.Ordinal)
            .Select(c => new
            {
                c.Type,
                c.AffectedComponent,
                c.Description,
                Impact = c.Impact.ToString()
            })
            .ToList();

        var json = JsonSerializer.Serialize(ordered);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
