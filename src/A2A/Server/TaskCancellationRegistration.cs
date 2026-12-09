namespace A2A;

internal sealed class TaskCancellationRegistration(Func<CancellationToken, Task> accept, Action complete) : IDisposable
{
    private Action? _complete = complete;

    internal Task AcceptAsync(CancellationToken cancellationToken) => accept(cancellationToken);

    public void Dispose() => Interlocked.Exchange(ref _complete, null)?.Invoke();
}
