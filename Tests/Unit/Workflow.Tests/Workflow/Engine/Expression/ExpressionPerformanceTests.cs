using Workflow.Workflow.Engine.Expression;
using FluentAssertions;
using Xunit;

namespace Workflow.Tests.Workflow.Engine.Expression;

public class ExpressionPerformanceTests
{
    private readonly IExpressionEvaluator _evaluator;

    public ExpressionPerformanceTests()
    {
        _evaluator = new ExpressionEvaluator();
    }

    [Fact]
    public void ExpressionEvaluation_ConcurrentAccess_IsThreadSafe()
    {
        // Arrange
        var expression = "amount > threshold && status == 'approved'";
        var variables = new Dictionary<string, object>
        {
            ["amount"] = 1500,
            ["threshold"] = 1000,
            ["status"] = "approved"
        };

        const int threadCount = 10;
        const int iterationsPerThread = 1000;
        var results = new bool[threadCount];
        var exceptions = new List<Exception>();

        // Act - Run multiple threads concurrently
        var tasks = Enumerable.Range(0, threadCount)
            .Select(threadIndex => Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < iterationsPerThread; i++)
                    {
                        var result = _evaluator.EvaluateExpression(expression, variables);
                        if (i == 0) results[threadIndex] = result; // Store first result for verification
                    }
                }
                catch (Exception ex)
                {
                    lock (exceptions)
                    {
                        exceptions.Add(ex);
                    }
                }
            }))
            .ToArray();

        Task.WaitAll(tasks);

        // Assert
        exceptions.Should().BeEmpty("No exceptions should occur during concurrent access");
        results.Should().OnlyContain(r => r == true, "All threads should produce the same result");
    }
}
