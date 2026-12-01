using Workflow.Domain.Committees;

namespace Workflow.Workflow.Activities.Approval;

public class ApprovalMemberResolver(
    ICommitteeRepository committeeRepository,
    ILogger<ApprovalMemberResolver> logger
) : IApprovalMemberResolver
{
    public async Task<ApprovalGroupInfo> ResolveMembersAsync(
        MemberSourceConfig config,
        Dictionary<string, object> variables,
        QuorumConfig? inlineQuorum,
        MajorityConfig? inlineMajority,
        CancellationToken ct = default)
    {
        return config.Type.ToLowerInvariant() switch
        {
            "inline" => ResolveInline(config, inlineQuorum, inlineMajority),
            "committee" => await ResolveFromCommittee(config, ct),
            "threshold" => await ResolveFromThreshold(config, variables, ct),
            _ => throw new InvalidOperationException($"Unknown memberSource type: {config.Type}")
        };
    }

    private static ApprovalGroupInfo ResolveInline(MemberSourceConfig config,
        QuorumConfig? quorum, MajorityConfig? majority)
    {
        if (config.Members is null || config.Members.Count == 0)
            throw new InvalidOperationException("Inline memberSource requires at least one member");

        var members = config.Members
            .Select(m => new ApprovalMemberInfo(m, null))
            .ToList();

        return new ApprovalGroupInfo(
            members,
            quorum ?? new QuorumConfig("Fixed", members.Count),
            NormalizeInlineMajority(majority),
            new List<ApprovalConditionInfo>(),
            null,
            null);
    }

    /// <summary>
    /// The Workflow Builder writes <c>majority: { type: 'count' | 'percent', value: N }</c>, a
    /// different vocabulary from <see cref="MajorityType"/>. Unmapped, <c>'count'</c> fails
    /// <c>Enum.TryParse</c> in CheckMajority, which returns false — so the round could never
    /// approve, silently. Map what we can and reject the rest loudly at Execute instead.
    /// </summary>
    private static MajorityConfig NormalizeInlineMajority(MajorityConfig? majority)
    {
        if (majority is null)
            return new MajorityConfig("Simple", "approve");

        if (Enum.GetNames<MajorityType>().Contains(majority.Type, StringComparer.OrdinalIgnoreCase))
            return majority;

        if (string.Equals(majority.Type, "count", StringComparison.OrdinalIgnoreCase))
        {
            if (majority.Value <= 0)
                throw new InvalidOperationException(
                    "Inline majority type 'count' requires a value greater than 0");

            return majority with { Type = nameof(MajorityType.FixedCount) };
        }

        // 'percent' has no backend equivalent — Simple/TwoThirds are hardcoded fractions, there is
        // no general percentage rule. Fail here rather than approve-never at vote time.
        throw new InvalidOperationException(
            $"Unsupported inline majority type '{majority.Type}'. Supported: " +
            $"{string.Join(", ", Enum.GetNames<MajorityType>())}, count");
    }

    private async Task<ApprovalGroupInfo> ResolveFromCommittee(MemberSourceConfig config, CancellationToken ct)
    {
        Committee? committee = null;

        if (config.CommitteeId.HasValue)
            committee = await committeeRepository.GetByIdWithMembersAsync(config.CommitteeId.Value, ct);
        else if (!string.IsNullOrEmpty(config.CommitteeCode))
            committee = await committeeRepository.GetByCodeAsync(config.CommitteeCode, ct);

        if (committee is null)
            throw new NotFoundException(
                $"Committee not found (code={config.CommitteeCode}, id={config.CommitteeId})");

        return MapCommitteeToGroupInfo(committee);
    }

    private async Task<ApprovalGroupInfo> ResolveFromThreshold(
        MemberSourceConfig config, Dictionary<string, object> variables, CancellationToken ct)
    {
        var match = ApprovalTierRule.MatchThreshold(config, variables);

        logger.LogInformation("Threshold resolution: value={Value} from expression '{Expression}'",
            match.Value, config.ValueExpression);

        var committee = await committeeRepository.GetByCodeAsync(match.Threshold.CommitteeCode, ct)
            ?? throw new NotFoundException(
                $"Committee with code '{match.Threshold.CommitteeCode}' not found for threshold match");

        logger.LogInformation("Threshold matched committee '{CommitteeCode}' for value {Value}",
            committee.Code, match.Value);

        return MapCommitteeToGroupInfo(committee);
    }

    private static ApprovalGroupInfo MapCommitteeToGroupInfo(Committee committee)
    {
        var activeMembers = committee.GetActiveMembers();
        if (activeMembers.Count == 0)
            throw new InvalidOperationException($"Committee '{committee.Code}' has no active members");

        var members = activeMembers
            .Select(m => new ApprovalMemberInfo(m.UserId, m.Position.ToString()))
            .ToList();

        var quorum = new QuorumConfig(committee.QuorumType.ToString(), committee.QuorumValue);
        var majority = new MajorityConfig(
            committee.MajorityType.ToString(), "approve", committee.MajorityValue);

        var conditions = committee.Conditions
            .Where(c => c.IsActive)
            .OrderBy(c => c.Priority)
            .Select(c => new ApprovalConditionInfo(
                c.ConditionType.ToString(), c.RoleRequired, c.MinVotesRequired))
            .ToList();

        return new ApprovalGroupInfo(members, quorum, majority, conditions,
            committee.Name, committee.Code, committee.VotingMode.ToString());
    }
}
