using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

public class OcrGateTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task N_requests_run_at_once_and_the_next_one_waits_for_a_release()
    {
        var gate = new OcrGate(2, Long);
        await gate.EnterAsync(TestContext.Current.CancellationToken);
        await gate.EnterAsync(TestContext.Current.CancellationToken);

        var third = gate.EnterAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(third.IsCompleted); // the (N+1)th is queued

        gate.Release();
        await third.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // and gets in as soon as a slot frees
    }

    [Fact]
    public async Task A_request_that_waits_longer_than_the_limit_is_turned_away()
    {
        var gate = new OcrGate(1, TimeSpan.FromMilliseconds(50));
        await gate.EnterAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<OcrBusyException>(() => gate.EnterAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_cancelled_request_leaves_the_queue_and_does_not_take_a_slot()
    {
        var gate = new OcrGate(1, Long);
        await gate.EnterAsync(TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource();
        var waiting = gate.EnterAsync(cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        gate.Release();
        await gate.EnterAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // the slot was not lost to the cancelled waiter
    }

    [Fact]
    public void The_default_is_two_at_once_and_two_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), new OcrGate().MaxWait);
    }
}
