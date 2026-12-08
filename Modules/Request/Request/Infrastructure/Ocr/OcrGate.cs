namespace Request.Infrastructure.Ocr;

/// <summary>Thrown when a request has waited too long for its turn at the OCR engine.</summary>
public sealed class OcrBusyException() : Exception("The OCR engine is busy with other requests.");

/// <summary>
/// Lets only a few requests run the OCR at the same time (render, detect, recognise, parse): one page already
/// keeps several cores busy, so unlimited parallel uploads would starve the rest of the API. Extra requests queue
/// and give up after <see cref="MaxWait"/>. A singleton for the process.
/// </summary>
public sealed class OcrGate(int maxConcurrent = 2, TimeSpan? maxWait = null)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, maxConcurrent));

    public TimeSpan MaxWait { get; } = maxWait ?? TimeSpan.FromMinutes(2);

    /// <summary>Waits for a slot. Leaves the queue when the request is cancelled; throws <see cref="OcrBusyException"/> after <see cref="MaxWait"/>. Call <see cref="Release"/> exactly once after a successful return.</summary>
    public async Task EnterAsync(CancellationToken cancellationToken)
    {
        if (!await _slots.WaitAsync(MaxWait, cancellationToken)) throw new OcrBusyException();
    }

    public void Release() => _slots.Release();
}
