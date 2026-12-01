using System.Globalization;
using System.Text.Json;
using Workflow.Workflow.Engine.Expression;
using Workflow.Workflow.Schema;

namespace Workflow.Workflow.Activities.Approval;

/// <summary>Committee tiers: the higher the number, the heavier the approval. Keyed by committee code.</summary>
public static class ApprovalTier
{
    public const int SubCommittee = 1;
    public const int Committee = 2;
    public const int CommitteeWithMeeting = 3;

    public static int? FromCommitteeCode(string? code) => code switch
    {
        "SUB_COMMITTEE" => SubCommittee,
        "COMMITTEE" => Committee,
        "COMMITTEE_WITH_MEETING" => CommitteeWithMeeting,
        _ => null
    };

    public static string? ToCommitteeCode(int tier) => tier switch
    {
        SubCommittee => "SUB_COMMITTEE",
        Committee => "COMMITTEE",
        CommitteeWithMeeting => "COMMITTEE_WITH_MEETING",
        _ => null
    };
}

/// <summary>The tier the instance's pinned schema picks on its own, and the value it picked from.</summary>
public record ApprovalTierCriterion(int Tier, decimal Value, string ValueKey, string ApprovalActivityId);

/// <summary>
/// A verifier's pick above the criterion, stored in the <see cref="ApprovalTierRule.OverrideVariable"/>
/// workflow variable until the approval round consumes it.
/// </summary>
// ApprovalActivityId: the threshold approval the criterion came from; only that activity applies the pick.
public record ApprovalTierOverride(
    int Tier, int CriterionTier, string Reason, string By, DateTime At, string ApprovalActivityId);

/// <summary>A matched threshold row and the value it matched on.</summary>
public record ThresholdMatch(decimal Value, ThresholdConfig Threshold);

/// <summary>
/// The single place that says which approval tier an instance falls in, and whether a verifier's
/// override of it is acceptable. Reads the instance's OWN pinned schema (v1-v3 key off facilityLimit,
/// v4+ off appraisalValue), so an old instance gets the floor the system would have applied anyway.
/// </summary>
public static class ApprovalTierRule
{
    public const string OverrideVariable = "approvalTierOverride";
    public const string VerificationActivityId = "int-appraisal-verification";
    public const string TierKey = "approvalTier";
    public const string ReasonKey = "approvalTierReason";
    public const string CriterionKey = "approvalCriterionTier";
    public const string ByKey = "approvalOverriddenBy";
    public const string AtKey = "approvalOverriddenAt";
    public const int MaxReasonLength = 500;
    public const int MaxRemarkLength = 4000; // CompletedTask.Remark column

    /// <summary>Input keys the server owns: stripped from client input, re-added only once validated.</summary>
    public static readonly string[] ReservedInputKeys = [TierKey, ReasonKey, CriterionKey, ByKey, AtKey];

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Evaluates a threshold memberSource against the instance variables. A missing value coerces to 0
    /// (lowest tier) because the expression fallback treats an unknown variable as false.
    /// </summary>
    public static ThresholdMatch MatchThreshold(MemberSourceConfig config, Dictionary<string, object> variables)
    {
        if (string.IsNullOrEmpty(config.ValueExpression))
            throw new InvalidOperationException("Threshold memberSource requires valueExpression");

        if (config.Thresholds is null || config.Thresholds.Count == 0)
            throw new InvalidOperationException("Threshold memberSource requires at least one threshold");

        decimal value;
        if (variables.TryGetValue(config.ValueExpression, out var rawValue))
        {
            // Workflow variables round-trip through JSON persistence, so primitive
            // values often come back as JsonElement. Convert.ToDecimal cannot handle
            // JsonElement directly (no IConvertible), so normalize first.
            if (!TryConvertToDecimal(rawValue, out value))
                throw new InvalidOperationException(
                    $"Could not convert value of '{config.ValueExpression}' (type {rawValue?.GetType().Name}) to decimal");
        }
        else
        {
            try
            {
                var result = new ExpressionEvaluator().EvaluateExpression(config.ValueExpression, variables);
                if (!TryConvertToDecimal(result, out value))
                    throw new InvalidOperationException(
                        $"Could not convert expression result of '{config.ValueExpression}' to decimal");
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Could not evaluate valueExpression '{config.ValueExpression}' from workflow variables", ex);
            }
        }

        // Sorted by maxValue ascending, null maxValue means unlimited
        var matched = config.Thresholds
            .OrderBy(t => t.MaxValue ?? decimal.MaxValue)
            .FirstOrDefault(t => t.MaxValue is null || value <= t.MaxValue)
            ?? throw new InvalidOperationException($"No threshold matched for value {value}");

        return new ThresholdMatch(value, matched);
    }

    /// <summary>
    /// The tier this schema picks without an override: the approval activity's threshold memberSource,
    /// mapped by committee code. Null when the schema has no threshold approval or the value cannot be
    /// evaluated, in which case no override can be honoured.
    /// </summary>
    public static ApprovalTierCriterion? GetCriterion(WorkflowSchema schema, Dictionary<string, object> variables) =>
        FindThresholdApproval(schema) is var (activityId, memberSource)
            ? CriterionFor(activityId, memberSource, variables)
            : null;

    /// <summary>The first approval activity with a threshold memberSource; null when none (or it is malformed).</summary>
    private static (string ActivityId, MemberSourceConfig Source)? FindThresholdApproval(WorkflowSchema schema)
    {
        try
        {
            foreach (var a in schema.Activities.Where(a => a.Type == ActivityTypes.ApprovalActivity
                                                           && a.Properties.ContainsKey("memberSource")))
            {
                var source = JsonSerializer.Deserialize<MemberSourceConfig>(
                    JsonSerializer.Serialize(a.Properties["memberSource"]), Json);
                if (string.Equals(source?.Type, "threshold", StringComparison.OrdinalIgnoreCase))
                    return (a.Id, source!);
            }
        }
        catch (JsonException)
        {
            // malformed memberSource: no criterion, never a 500
        }

        return null;
    }

    /// <summary>Why <see cref="GetCriterion"/> found nothing, as the 400 to answer a pick with.</summary>
    public static BadRequestException NoCriterion(WorkflowSchema schema, Dictionary<string, object> variables) =>
        FindThresholdApproval(schema) is var (_, source)
        && !string.IsNullOrEmpty(source.ValueExpression)
        && !variables.ContainsKey(source.ValueExpression)
            ? new BadRequestException(
                $"The appraisal's {source.ValueExpression} is not recorded yet, so the approval tier cannot be chosen.",
                null, "APPROVAL_TIER_VALUE_MISSING")
            : new BadRequestException(
                "This workflow version has no approval tier to choose from.", null, "APPROVAL_TIER_UNAVAILABLE");

    /// <summary>The meeting activities one step can go to directly (the engine's tier-3 redirect follows these).</summary>
    public static List<ActivityDefinition> MeetingsFrom(WorkflowSchema schema, string fromActivityId)
    {
        var targets = schema.Transitions.Where(t => t.From == fromActivityId).Select(t => t.To).ToHashSet();
        return schema.Activities.Where(a => a.Type == ActivityTypes.MeetingActivity && targets.Contains(a.Id)).ToList();
    }

    /// <summary>
    /// True when a tier-3 pick can actually reach a meeting: some step has both an edge to this approval
    /// and an edge to a meeting. Exactly the shape the engine's redirect needs, so a pick is accepted
    /// if and only if the redirect can honour it.
    /// </summary>
    public static bool CanReachMeetingBefore(WorkflowSchema schema, string approvalActivityId) =>
        schema.Transitions.Where(t => t.To == approvalActivityId).Select(t => t.From).Distinct()
            .Any(from => MeetingsFrom(schema, from).Count > 0);

    /// <summary>
    /// The criterion of one approval activity's threshold memberSource. Null for a non-threshold source,
    /// an unevaluable value, or when the instance has not recorded the value variable at all (no
    /// criterion to compare a pick with, so the picker stays hidden; routing itself still coerces to 0).
    /// Also the approval-time re-check, so the floor is judged on the values the round actually sees.
    /// </summary>
    public static ApprovalTierCriterion? CriterionFor(
        string activityId, MemberSourceConfig memberSource, Dictionary<string, object> variables)
    {
        if (!string.Equals(memberSource.Type, "threshold", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(memberSource.ValueExpression)
            || !variables.ContainsKey(memberSource.ValueExpression))
            return null;

        try
        {
            var match = MatchThreshold(memberSource, variables);
            return ApprovalTier.FromCommitteeCode(match.Threshold.CommitteeCode) is { } tier
                ? new ApprovalTierCriterion(tier, match.Value, memberSource.ValueExpression, activityId)
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keys a client may never write: the server-owned pick keys (any casing) and the override variable
    /// itself, which an activity that copies its resume input into variables would otherwise store.
    /// </summary>
    public static bool IsServerOwned(string key) =>
        key.Equals(OverrideVariable, StringComparison.OrdinalIgnoreCase)
        || ReservedInputKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the verifier's completion input asks for, checked against the criterion. Null when there is
    /// no override: no tier sent, or the tier equals the criterion (nothing changes versus today).
    /// Throws a 400 for a tier outside 1-3, a tier below the criterion, or a missing/oversized reason
    /// when the tier is above it. The input is client-controlled, so nothing here is trusted.
    /// </summary>
    public static ApprovalTierOverride? FromVerificationInput(
        IReadOnlyDictionary<string, object> input, ApprovalTierCriterion criterion, string by, DateTime at)
    {
        if (!HasTier(input)) return null;

        if (!int.TryParse(Text(input[TierKey]), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tier)
            || tier is < ApprovalTier.SubCommittee or > ApprovalTier.CommitteeWithMeeting)
            throw new BadRequestException("approvalTier must be 1, 2 or 3.", null, "APPROVAL_TIER_INVALID");

        if (tier < criterion.Tier)
            throw new BadRequestException(
                $"approvalTier {tier} is below the required tier {criterion.Tier} for this appraisal value.",
                null, "APPROVAL_TIER_BELOW_CRITERION");

        if (tier == criterion.Tier) return null;

        var reason = input.TryGetValue(ReasonKey, out var rawReason) ? Text(rawReason)?.Trim() : null;
        if (string.IsNullOrEmpty(reason))
            throw new BadRequestException(
                "approvalTierReason is required when choosing a tier above the required one.",
                null, "APPROVAL_TIER_REASON_REQUIRED");
        if (reason.Length > MaxReasonLength)
            throw new BadRequestException(
                $"approvalTierReason must not exceed {MaxReasonLength} characters.",
                null, "APPROVAL_TIER_REASON_TOO_LONG");

        return new ApprovalTierOverride(tier, criterion.Tier, reason, by, at, criterion.ApprovalActivityId);
    }

    /// <summary>True when a non-blank approvalTier was sent (absent, null and blank all mean no pick).</summary>
    public static bool HasTier(IReadOnlyDictionary<string, object> input) =>
        input.TryGetValue(TierKey, out var raw) && !string.IsNullOrWhiteSpace(
            raw is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : Text(raw));

    /// <summary>The stored override, or null when none is set (absent, or cleared to "").</summary>
    public static ApprovalTierOverride? ReadOverride(IDictionary<string, object> variables) =>
        variables.TryGetValue(OverrideVariable, out var raw)
            ? raw switch
            {
                ApprovalTierOverride o => o,
                JsonElement { ValueKind: JsonValueKind.Object } je => je.Deserialize<ApprovalTierOverride>(Json),
                _ => null
            }
            : null;

    /// <summary>
    /// The completed task's Remark for a pick: the user's own comment, then the tier line. Throws a 400
    /// instead of truncating when it would not fit the Remark column.
    /// </summary>
    public static string BuildRemark(string? userComment, ApprovalTierOverride pick)
    {
        var line = $"Approval tier {pick.Tier} (criterion {pick.CriterionTier}): {pick.Reason}";
        var comment = userComment?.TrimEnd();
        var remark = string.IsNullOrWhiteSpace(comment) ? line : $"{comment}\n{line}";
        if (remark.Length > MaxRemarkLength)
            throw new BadRequestException(
                $"The comment is too long to record the approval tier with it (limit {MaxRemarkLength} characters in total).",
                null, "APPROVAL_TIER_REMARK_TOO_LONG");
        return remark;
    }

    private static string? Text(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        JsonElement je => je.GetRawText(),
        _ => value?.ToString()
    };

    private static bool TryConvertToDecimal(object? value, out decimal result)
    {
        result = 0m;
        if (value is null) return false;

        if (value is JsonElement je)
        {
            return je.ValueKind switch
            {
                JsonValueKind.Number => je.TryGetDecimal(out result),
                JsonValueKind.String => decimal.TryParse(je.GetString(), out result),
                _ => false
            };
        }

        if (value is IConvertible)
        {
            try { result = Convert.ToDecimal(value); return true; }
            catch { return false; }
        }

        return decimal.TryParse(value.ToString(), out result);
    }
}
