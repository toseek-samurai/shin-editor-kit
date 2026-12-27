namespace EditorKit.Avalonia;

// Single UI-thread owner. At most one active provider call and one replaceable
// pending request, even when an extension does not cooperate with cancellation.
internal sealed class LanguageWorker<T>
{
    private sealed record Request(Func<CancellationToken, ValueTask<T>> Run, Action<T> Publish,
        Action<Exception> Failed, int Delay);

    private Request? pending;
    private CancellationTokenSource? running;

    public bool IsBusy => pending is not null || running is { IsCancellationRequested: false };

    public void Cancel()
    {
        pending = null;
        running?.Cancel();
    }

    public void Submit(Func<CancellationToken, ValueTask<T>> run, Action<T> publish,
        Action<Exception> failed, int delay = 0)
    {
        pending = new(run, publish, failed, delay);
        if (running is null) _ = PumpAsync();
        else running.Cancel();
    }

    private async Task PumpAsync()
    {
        while (pending is { } request)
        {
            pending = null;
            using var source = new CancellationTokenSource();
            running = source;
            var token = source.Token;
            try
            {
                if (request.Delay > 0) await Task.Delay(request.Delay, token);
                T result;
                try
                {
                    result = await Task.Run(async () => await request.Run(token), token);
                }
                catch (Exception e)
                {
                    if (!token.IsCancellationRequested) request.Failed(e);
                    continue;
                }
                if (!token.IsCancellationRequested) request.Publish(result);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { running = null; }
        }
    }
}
