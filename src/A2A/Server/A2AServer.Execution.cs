using A2A.Extensions;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace A2A;

public partial class A2AServer
{
    private readonly object _executionGate = new();
    private readonly HashSet<ServerExecution> _executions = [];
    private Task? _shutdown;

    internal async Task StopAsync(CancellationToken cancellationToken)
    {
        Task shutdown;
        lock (_executionGate)
        {
            _shutdown ??= Task.WhenAll(_executions.Select(item => item.StopAsync(CancellationToken.None)));
            shutdown = _shutdown;
        }
        try
        {
            await shutdown.WaitAsync(cancellationToken).ConfigureAwait(false);
            _pushNotifications?.Abandon();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _pushNotifications?.Abandon();
            lock (_executionGate)
            {
                _logger.ServerShutdownAbandoned(_executions.Count);
                foreach (var execution in _executions)
                {
                    execution.Abandon();
                }
            }
            throw;
        }
    }

    private ServerExecution StartExecution(RequestContext context, bool detachedLifetime, bool cancelHandler, CancellationToken cancellationToken)
        => StartExecution(context.TaskId, token => RefreshExecutionContextAsync(context, cancelHandler, token),
            detachedLifetime, cancelHandler, cancellationToken);

    private ServerExecution StartExecution(string taskId, Func<CancellationToken, Task<RequestContext>> initializeContext,
        bool detachedLifetime, bool cancelHandler, CancellationToken cancellationToken,
        Func<TaskContinuationContext, CancellationToken, Task>? producer = null, TaskContinuationProgress? progress = null)
    {
        lock (_executionGate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            var execution = new ServerExecution(this, taskId, initializeContext, detachedLifetime, cancelHandler,
                producer, progress, cancellationToken);
            _executions.Add(execution);
            execution.Start();
            return execution;
        }
    }

    private void CompleteExecution(ServerExecution execution)
    {
        lock (_executionGate)
        {
            _executions.Remove(execution);
        }
    }

    private sealed class ServerExecution
    {
        private readonly A2AServer _server;
        private readonly bool _cancelHandler;
        private readonly Func<CancellationToken, Task<RequestContext>> _initializeContext;
        private readonly Func<TaskContinuationContext, CancellationToken, Task>? _producer;
        private readonly TaskContinuationProgress? _progress;
        private readonly CancellationToken _requestToken;
        private readonly AgentEventQueue _events;
        private readonly Channel<StreamResponse> _responses = Channel.CreateBounded<StreamResponse>(
            new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        private readonly CancellationTokenSource _cancellation;
        private readonly CancellationTokenSource _admissionCancellation = new();
        private readonly CancellationTokenSource _responseStop = new();
        private readonly CancellationToken _executionToken;
        private readonly CancellationToken _responseToken;
        private readonly object _gate = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _cancelCallbacks;
        private bool _finished;
        private bool _abandoned;
        private int _pendingCancellationDecisions;
        private TaskCompletionSource? _cancellationDecision;
        private RequestContext? _context;
        private Exception? _failure;
        private Exception? _producerFailure;

        internal ServerExecution(A2AServer server, string taskId, Func<CancellationToken, Task<RequestContext>> initializeContext,
            bool detachedLifetime, bool cancelHandler,
            Func<TaskContinuationContext, CancellationToken, Task>? producer, TaskContinuationProgress? progress, CancellationToken requestToken)
        {
            _server = server;
            TaskId = taskId;
            _initializeContext = initializeContext;
            _producer = producer;
            _progress = progress;
            DetachedLifetime = detachedLifetime;
            _cancelHandler = cancelHandler;
            // Cancellation may need to emit cleanup events before it signals the gate owner.
            _events = cancelHandler
                ? new AgentEventQueue(new UnboundedChannelOptions { SingleWriter = false, SingleReader = true })
                : new AgentEventQueue();
            _requestToken = requestToken;
            _cancellation = detachedLifetime
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(requestToken);
            _executionToken = _cancellation.Token;
            _responseToken = _responseStop.Token;
            if (producer is not null)
            {
                _responseStop.Cancel();
            }
        }

        internal RequestContext Context => _context ?? throw new InvalidOperationException("Execution context has not been initialized.");
        internal string TaskId { get; }
        internal bool IsProactive => _producer is not null;
        internal bool DetachedLifetime { get; }

        internal async Task<TaskContinuationResult> ContinueAsync(CancellationToken cancellationToken)
        {
            await _completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_failure is not null)
            {
                throw _failure;
            }
            return _progress!.Result!;
        }

        [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks",
            Justification = "Lease admission is a context-free semaphore wait registered before background processing.")]
        internal void Start()
        {
            var initialization = CancellationTokenSource.CreateLinkedTokenSource(_requestToken, _executionToken);
            bool isBlockingInbound = !DetachedLifetime && !IsProactive && !_cancelHandler;
            var pendingLease = _server._notifier.AcquireTaskExecutionLockAsync(TaskId,
                _cancelHandler ? _admissionCancellation.Token : initialization.Token,
                isBlockingInbound: isBlockingInbound,
                prioritizeCancellation: _cancelHandler,
                beginCancellation: isBlockingInbound ? BeginTaskCancellation : null);
            _ = Task.Run(() => RunAsync(pendingLease, initialization, CancellationToken.None), CancellationToken.None);
        }

        internal IAsyncEnumerable<StreamResponse> ReadAllAsync(CancellationToken cancellationToken) =>
            _responses.Reader.ReadAllAsync(cancellationToken);

        internal void Detach()
        {
            lock (_gate)
            {
                if (!_finished)
                {
                    // Only the response-channel writer observes this token, not agent code.
                    _responseStop.Cancel();
                }
            }
        }

        private TaskCancellationRegistration BeginTaskCancellation()
        {
            lock (_gate)
            {
                _pendingCancellationDecisions++;
                _cancellationDecision ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return new TaskCancellationRegistration(
                    token => CancelAsync(cancelAdmission: false, token), CompleteCancellationDecision);
            }
        }

        private void CompleteCancellationDecision()
        {
            lock (_gate)
            {
                if (--_pendingCancellationDecisions == 0)
                {
                    _cancellationDecision!.TrySetResult();
                    _cancellationDecision = null;
                }
            }
        }

        internal Task CancelAsync(bool cancelAdmission, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_finished)
                {
                    _cancelCallbacks ??= _cancellation.CancelAsync();
                    if (cancelAdmission && !_admissionCancellation.IsCancellationRequested)
                    {
                        _responseStop.Cancel();
                        _cancelCallbacks = Task.WhenAll(_cancelCallbacks, _admissionCancellation.CancelAsync());
                    }
                }
                var callbacks = _cancelCallbacks ?? Task.CompletedTask;
                return callbacks.WaitAsync(cancellationToken);
            }
        }

        internal async Task StopAsync(CancellationToken cancellationToken)
        {
            Detach();
            try
            {
                await CancelAsync(cancelAdmission: false, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await _completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        internal void Abandon()
        {
            Volatile.Write(ref _abandoned, true);
            _events.Complete();
            Detach();
        }

        internal async Task AbortAsync(CancellationToken cancellationToken)
        {
            Abandon();
            await StopAsync(cancellationToken).ConfigureAwait(false);
        }

        [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks",
            Justification = "Execution leases and owner-change signals have no synchronization-context dependency.")]
        private async Task RunAsync(Task<IDisposable> pendingLease, CancellationTokenSource initialization,
            CancellationToken cancellationToken)
        {
            Task? producer = null;
            Exception? failure = null;
            Exception? queueFailure = null;
            IDisposable? executionLease = null;
            using var initializationLifetime = initialization;
            // Detached shutdown drains cleanup events; explicit task cancellation interrupts admission.
            var admissionToken = IsProactive ? _executionToken
                : DetachedLifetime ? _admissionCancellation.Token : CancellationToken.None;
            try
            {
                while (_cancelHandler && !pendingLease.IsCompleted)
                {
                    var owner = _server._notifier.GetTaskExecutionLockState(TaskId);
                    if (owner.IsBlockingInbound)
                    {
                        // Let cancellation signal request-bound work before joining its publication.
                        _context = await _initializeContext(initialization.Token).ConfigureAwait(false);
                        var cancellation = owner.BeginCancellation?.Invoke();
                        producer = Task.Run(() => ExecuteEarlyCancellationAsync(cancellation, _executionToken), CancellationToken.None);
                        await Task.WhenAny(pendingLease, producer).WaitAsync(initialization.Token).ConfigureAwait(false);
                        if (producer.IsFaulted || producer.IsCanceled)
                        {
                            await producer.ConfigureAwait(false);
                        }
                        break;
                    }
                    await Task.WhenAny(pendingLease, owner.Changed).WaitAsync(initialization.Token).ConfigureAwait(false);
                }

                executionLease = await pendingLease.WaitAsync(initialization.Token).ConfigureAwait(false);
                _context ??= await _initializeContext(initialization.Token).ConfigureAwait(false);
                if (!_cancelHandler &&
                    Context.IsContinuation &&
                    Context.IncomingMessage is not null &&
                    _server._options.AutoAppendHistory)
                {
                    await _server.ApplyEventAsync(new StreamResponse { Message = Context.Message },
                        Context, initialization.Token, admissionToken).ConfigureAwait(false);
                }

                producer ??= Task.Run(() => ExecuteHandlerAsync(_executionToken), CancellationToken.None);
                if (Context.StreamingResponse &&
                    Context.Task is not null)
                {
                    var initial = await _server._taskStore.GetTaskAsync(Context.TaskId, initialization.Token).ConfigureAwait(false)
                        ?? throw new A2AException("Task not found.", A2AErrorCode.TaskNotFound);
                    await WriteResponseAsync(new StreamResponse { Task = initial }, _responseToken).ConfigureAwait(false);
                    if (initial.Status.State.IsTerminal())
                    {
                        Detach();
                        _responses.Writer.TryComplete();
                    }
                }

                // One reader owns persistence/publication for the entire execution. A paused
                // or disconnected SDK enumerator never owns this producer's bounded queue.
                var readerToken = IsProactive ? _executionToken : cancellationToken;
                await using var events = _events.GetAsyncEnumerator(readerToken);
                while (true)
                {
                    try
                    {
                        if (!await events.MoveNextAsync().ConfigureAwait(false))
                        {
                            break;
                        }
                    }
                    catch (Exception exception)
                    {
                        queueFailure = exception;
                        throw;
                    }
                    var response = events.Current;
                    if (Volatile.Read(ref _abandoned))
                    {
                        throw new OperationCanceledException("Agent event publication was abandoned.", _executionToken);
                    }
                    // Task cancellation stops production, not already queued inbound cleanup.
                    var persistenceToken = DetachedLifetime ? CancellationToken.None
                        : !_cancelHandler && !IsProactive ? _requestToken : _executionToken;
                    if (await _server.ApplyEventAsync(response, Context, persistenceToken, admissionToken).ConfigureAwait(false))
                    {
                        await WriteResponseAsync(response, _responseToken).ConfigureAwait(false);
                    }
                }
                await producer.ConfigureAwait(false);
                _server.RecordUnusedInlinePush(Context);
                if (IsProactive)
                {
                    _executionToken.ThrowIfCancellationRequested();
                }
                if (_progress is { PersistedEventCount: 0 })
                {
                    throw _progress.Error(TaskContinuationFailureKind.NoEvents, "The continuation producer did not persist any events.");
                }
            }
            catch (Exception exception)
            {
                failure = exception;
                if (exception is not OperationCanceledException ||
                    !_executionToken.IsCancellationRequested)
                {
                    _server._logger.BackgroundEventProcessingFailed(exception, TaskId);
                }

                // A failed consumer must release blocked writers, cancel and join the handler
                // before its CTS or tracking entry can be retired.
                _events.Complete();
                try
                {
                    await CancelAsync(cancelAdmission: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cancellationError)
                {
                    _server._logger.BackgroundEventProcessingFailed(cancellationError, TaskId);
                }
                if (producer is not null)
                {
                    try
                    {
                        await producer.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_executionToken.IsCancellationRequested)
                    {
                        // The producer observed the cancellation requested above.
                    }
                    catch (ChannelClosedException)
                    {
                        // Closing the failed consumer's queue releases cleanup writes too.
                    }
                    catch (Exception producerError)
                    {
                        if (!ReferenceEquals(exception, producerError))
                        {
                            _server._logger.BackgroundEventProcessingFailed(producerError, TaskId);
                        }
                    }
                }
                if (executionLease is null)
                {
                    if (_cancelHandler)
                    {
                        // Keep cancellation priority until its early handler and cleanup retire.
                        await _admissionCancellation.CancelAsync().ConfigureAwait(false);
                    }
                    try
                    {
                        // Cancellation may race successful acquisition; join it and release any lease.
                        executionLease = await pendingLease.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (initialization.IsCancellationRequested)
                    {
                        // The pending acquisition was withdrawn before its tracking entry is retired.
                    }
                }
                bool markFailed = DetachedLifetime &&
                    producer is not null &&
                    exception is not (PushNotificationAdmissionException or OperationCanceledException) &&
                    !Volatile.Read(ref _abandoned);
                if (markFailed)
                {
                    await _server.TryTransitionToFailedAsync(Context, cancellationToken, admissionToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Task callbacks;
                lock (_gate)
                {
                    _finished = true;
                    callbacks = _cancelCallbacks ?? Task.CompletedTask;
                }
                try
                {
                    await callbacks.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    failure ??= exception;
                    _server._logger.BackgroundEventProcessingFailed(exception, TaskId);
                }
                if (_progress is not null && failure is not null)
                {
                    bool producerFailed = ReferenceEquals(failure, _producerFailure) || ReferenceEquals(failure, queueFailure);
                    var continuationError = producerFailed ? null : failure as TaskContinuationException;
                    var kind = continuationError is not null
                        ? continuationError.FailureKind
                        : failure is OperationCanceledException
                            ? TaskContinuationFailureKind.Cancellation
                            : producerFailed
                                ? TaskContinuationFailureKind.Producer
                                : _progress.FailureKind;
                    failure = _progress.Error(kind,
                        continuationError is not null
                            ? continuationError.Message
                            : $"Task continuation failed: {kind}. Committed events have not been rolled back.",
                        continuationError is not null ? continuationError.InnerException : failure);
                }
                _failure = failure;
                _cancellation.Dispose();
                _admissionCancellation.Dispose();
                _responseStop.Dispose();
                executionLease?.Dispose();
                _responses.Writer.TryComplete(failure);
                _server.CompleteExecution(this);
                _completion.TrySetResult();
            }
        }

        private async Task ExecuteEarlyCancellationAsync(
            TaskCancellationRegistration? cancellation, CancellationToken cancellationToken)
        {
            using (cancellation)
            {
                await ExecuteHandlerAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (cancellation is not null)
                {
                    await cancellation.AcceptAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task ExecuteHandlerAsync(CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_producer is not null)
                {
                    await _producer(new TaskContinuationContext(Context.Task!, _events, Context), cancellationToken).ConfigureAwait(false);
                }
                else if (_cancelHandler)
                {
                    await _server._handler.CancelAsync(Context, _events, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    while (true)
                    {
                        Task? decision;
                        lock (_gate)
                        {
                            decision = _cancellationDecision?.Task;
                        }
                        if (decision is null)
                        {
                            break;
                        }
                        await decision.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    await _server._handler.ExecuteAsync(Context, _events, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                _producerFailure = exception;
                throw;
            }
            finally
            {
                _events.Complete();
            }
        }

        private async Task WriteResponseAsync(StreamResponse response, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await _responses.Writer.WriteAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Detached consumers do not receive more responses. Persistence and push continue.
            }
        }
    }
}
