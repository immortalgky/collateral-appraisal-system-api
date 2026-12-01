using System.Text.Json;
using FluentAssertions;
using Shared.Exceptions;
using Workflow.Workflow.Activities.Approval;
using Workflow.Workflow.Activities.Core;
using Workflow.Workflow.Schema;

namespace Workflow.Tests.Workflow.Activities;

public class ApprovalTierRuleTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 10, 0, 0);

    /// <summary>A schema whose approval picks the committee off <paramref name="valueKey"/> (v1-v3: facilityLimit).</summary>
    private static WorkflowSchema SchemaKeyedOn(string valueKey) => new()
    {
        Activities =
        [
            new ActivityDefinition
            {
                Id = "pending-approval",
                Type = ActivityTypes.ApprovalActivity,
                Properties = new Dictionary<string, object>
                {
                    ["memberSource"] = JsonDocument.Parse($$"""
                        {
                          "type": "threshold",
                          "valueExpression": "{{valueKey}}",
                          "thresholds": [
                            { "maxValue": 9999999.99, "committeeCode": "SUB_COMMITTEE" },
                            { "maxValue": 30000000, "committeeCode": "COMMITTEE" },
                            { "maxValue": null, "committeeCode": "COMMITTEE_WITH_MEETING" }
                          ]
                        }
                        """).RootElement.Clone()
                }
            }
        ]
    };

    [Theory]
    [InlineData("facilityLimit", 40_000_000, 1_000_000, 3)] // old pin: judged on the facility, not the appraisal
    [InlineData("appraisalValue", 40_000_000, 1_000_000, 1)]
    [InlineData("appraisalValue", 1_000_000, 30_000_000, 2)] // boundary is inclusive
    public void Criterion_FollowsThePinnedSchemasValueKey(string key, int facilityLimit, int appraisalValue, int tier)
    {
        var variables = new Dictionary<string, object>
        {
            ["facilityLimit"] = (decimal)facilityLimit,
            ["appraisalValue"] = (decimal)appraisalValue
        };

        var criterion = ApprovalTierRule.GetCriterion(SchemaKeyedOn(key), variables);

        criterion!.Tier.Should().Be(tier);
        criterion.ValueKey.Should().Be(key);
    }

    [Fact]
    public void Criterion_MissingValue_IsNull_SoNoPickCanBeJudged()
    {
        // Routing still coerces a missing value to 0 (lowest tier); there is just no criterion to offer.
        ApprovalTierRule.GetCriterion(SchemaKeyedOn("appraisalValue"), new Dictionary<string, object>())
            .Should().BeNull();
        ApprovalTierRule.MatchThreshold(
                JsonSerializer.Deserialize<MemberSourceConfig>(
                    """{"type":"threshold","valueExpression":"appraisalValue","thresholds":[{"maxValue":null,"committeeCode":"SUB_COMMITTEE"}]}""",
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!,
                new Dictionary<string, object>())
            .Value.Should().Be(0);
    }

    [Fact]
    public void Criterion_SchemaWithoutThresholdApproval_IsNull()
    {
        ApprovalTierRule.GetCriterion(new WorkflowSchema(), new Dictionary<string, object>()).Should().BeNull();
    }

    [Fact]
    public void Criterion_MalformedMemberSource_IsNull_NotAnException()
    {
        var schema = new WorkflowSchema
        {
            Activities =
            [
                new ActivityDefinition
                {
                    Id = "pending-approval",
                    Type = ActivityTypes.ApprovalActivity,
                    Properties = new Dictionary<string, object>
                    {
                        ["memberSource"] = JsonDocument.Parse("""{ "type": "threshold", "thresholds": "oops" }""")
                            .RootElement.Clone()
                    }
                }
            ]
        };

        ApprovalTierRule.GetCriterion(schema, new Dictionary<string, object>()).Should().BeNull();
    }

    private static readonly ApprovalTierCriterion Committee = new(ApprovalTier.Committee, 25_000_000m, "appraisalValue", "pending-approval");

    private static Dictionary<string, object> Input(object? tier, object? reason = null)
    {
        var input = new Dictionary<string, object>();
        if (tier is not null) input["approvalTier"] = tier;
        if (reason is not null) input["approvalTierReason"] = reason;
        return input;
    }

    [Fact]
    public void NoTier_NoOverride() =>
        ApprovalTierRule.FromVerificationInput(Input(null, "ignored"), Committee, "v", Now).Should().BeNull();

    [Fact]
    public void TierEqualToCriterion_NoOverride() =>
        ApprovalTierRule.FromVerificationInput(Input(2), Committee, "v", Now).Should().BeNull();

    [Fact]
    public void TierAboveCriterion_WithReason_IsTrimmedAndStamped()
    {
        var result = ApprovalTierRule.FromVerificationInput(Input(3, "  large exposure  "), Committee, "P1234", Now);

        result.Should().Be(new ApprovalTierOverride(3, 2, "large exposure", "P1234", Now, "pending-approval"));
    }

    [Theory]
    [InlineData(1, "APPROVAL_TIER_BELOW_CRITERION")]
    [InlineData(0, "APPROVAL_TIER_INVALID")]
    [InlineData(4, "APPROVAL_TIER_INVALID")]
    [InlineData("two", "APPROVAL_TIER_INVALID")]
    [InlineData("2.5", "APPROVAL_TIER_INVALID")]
    public void BadTier_IsRejected(object tier, string code)
    {
        var act = () => ApprovalTierRule.FromVerificationInput(Input(tier, "r"), Committee, "v", Now);

        act.Should().Throw<BadRequestException>().Which.Code.Should().Be(code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TierAboveCriterion_WithoutReason_IsRejected(string? reason)
    {
        var act = () => ApprovalTierRule.FromVerificationInput(Input(3, reason), Committee, "v", Now);

        act.Should().Throw<BadRequestException>().Which.Code.Should().Be("APPROVAL_TIER_REASON_REQUIRED");
    }

    [Fact]
    public void ReasonOver500Chars_IsRejected_ButExactly500IsFine()
    {
        ApprovalTierRule.FromVerificationInput(Input(3, new string('x', 500)), Committee, "v", Now).Should().NotBeNull();

        var act = () => ApprovalTierRule.FromVerificationInput(Input(3, new string('x', 501)), Committee, "v", Now);
        act.Should().Throw<BadRequestException>().Which.Code.Should().Be("APPROVAL_TIER_REASON_TOO_LONG");
    }

    [Fact]
    public void Remark_IsRejectedNotTruncated_WhenTheCommentLeavesNoRoomForTheTierLine()
    {
        var pick = new ApprovalTierOverride(3, 2, "reason", "v", Now, "pending-approval");

        ApprovalTierRule.BuildRemark("ok", pick).Should().Be("ok\nApproval tier 3 (criterion 2): reason");

        var act = () => ApprovalTierRule.BuildRemark(new string('x', 3990), pick);
        act.Should().Throw<BadRequestException>().Which.Code.Should().Be("APPROVAL_TIER_REMARK_TOO_LONG");
    }
}
