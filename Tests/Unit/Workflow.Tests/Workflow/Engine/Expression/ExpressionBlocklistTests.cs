using FluentAssertions;
using Workflow.Workflow.Engine.Expression;
using Xunit;

namespace Workflow.Tests.Workflow.Engine.Expression;

/// <summary>
/// The injection blocklist must match whole identifiers, not substrings: production variables such as
/// <c>documentCount</c> or <c>processType</c> are legitimate, while <c>document.cookie</c> or
/// <c>eval(</c> are not.
/// </summary>
public class ExpressionBlocklistTests
{
    private readonly ExpressionEvaluator _evaluator = new();

    [Theory]
    [InlineData("documentCount == 1")]
    [InlineData("processType == 'A'")]
    [InlineData("globalFlag == true")]
    [InlineData("thisWeek != 'x'")]
    public void IdentifierThatMerelyContainsABlockedWord_IsAllowed(string expression)
    {
        _evaluator.ValidateExpression(expression, out var error).Should().BeTrue(error);

        var variables = new Dictionary<string, object>
        {
            ["documentCount"] = 1, ["processType"] = "A", ["globalFlag"] = true, ["thisWeek"] = "y"
        };
        _evaluator.EvaluateExpression(expression, variables).Should().BeTrue();
    }

    [Theory]
    [InlineData("document.cookie == 'x'", "document")]
    [InlineData("eval(x) == 1", "eval")]
    [InlineData("this == 1", "this")]
    [InlineData("__proto__ == 1", "__proto__")]
    [InlineData("DOCUMENT == 1", "document")]
    public void BlockedWordAsAWholeIdentifier_IsRejected(string expression, string keyword)
    {
        _evaluator.ValidateExpression(expression, out var error).Should().BeFalse();
        error.Should().Contain($"prohibited keyword: {keyword}");

        var act = () => _evaluator.EvaluateExpression(expression, new Dictionary<string, object>());
        act.Should().Throw<ExpressionEvaluationException>();
    }
}
