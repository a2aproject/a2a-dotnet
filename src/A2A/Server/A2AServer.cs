using A2A.Extensions;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace A2A;

/// <summary>
/// A2A server: orchestrates request lifecycle, context resolution, task persistence,
/// history management, terminal state guards, cancel support, and observability.
/// Implements <see cref="IA2ARequestHandler"/> for the easy path where agent authors
/// provide an <see cref="IAgentHandler"/> and the SDK handles everything else.
/// </summary>
public partial class A2AServer : IA2ARequestHandler, IAsyncDisposable
{
    private readonly IAgentHandler _handler;
    private readonly ITaskStore _taskStore;
    private readonly ChannelEventNotifier _notifier;
    private readonly ILogger<A2AServer> _logger;
    private readonly A2AServerOptions _options;

    /// <summary>Initializes a new instance of the <see cref="A2AServer"/> class.</summary>
    /// <param name="handler">The agent handler that provides execution logic.</param>
    /// <param name="taskStore">The task store used for persistence.</param>
    /// <param name="notifier">The event notifier for live event streaming and per-task locking.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="options">Optional configuration options.</param>
    public A2AServer(IAgentHandler handler, ITaskStore taskStore,
        ChannelEventNotifier notifier, ILogger<A2AServer> logger,
        A2AServerOptions? options = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _taskStore = taskStore ?? throw new ArgumentNullException(nameof(taskStore));
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new A2AServerOptions();
    }

    /// <summary>Cancels and joins all active and detached producers and their event publication.</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (_pushNotifications is not null)
        {
            await _pushNotifications.DisposeAsync().ConfigureAwait(false);
        }
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public virtual async Task<SendMessageResponse> SendMessageAsync(
        SendMessageRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        using var activity = A2ADiagnostics.Source.StartActivity("A2AServer.SendMessage", ActivityKind.Internal);
        var stopwatch = Stopwatch.StartNew();
        RequestContext? context = null;
        ServerExecution? execution = null;

        try
        {
            A2ADiagnostics.RequestCount.Add(1);

            ValidateMessage(request.Message);
            context = await ResolveContextAsync(request, streamingResponse: false, requestContext, cancellationToken).ConfigureAwait(false);
            TagActivity(activity, context);
            GuardTerminalState(context);

            bool returnImmediately = (request.Configuration?.ReturnImmediately).GetValueOrDefault();
            execution = StartExecution(context, returnImmediately, cancelHandler: false, cancellationToken);

            if (returnImmediately)
            {
                var immediateResponse = await MaterializeReturnImmediatelyResponseAsync(
                    execution, context, cancellationToken).ConfigureAwait(false);
                return PrepareMessageResponse(immediateResponse, context);
            }

            var result = await MaterializeResponseAsync(execution, context, cancellationToken).ConfigureAwait(false);

            return PrepareMessageResponse(result, context);
        }
        catch (Exception ex)
        {
            if (execution is not null)
            {
                await execution.AbortAsync(CancellationToken.None).ConfigureAwait(false);
            }

            A2ADiagnostics.ErrorCount.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RecordException(activity, ex);
            throw;
        }
        finally
        {
            A2ADiagnostics.RequestDuration.Record(stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    /// <inheritdoc />
    public virtual async IAsyncEnumerable<StreamResponse> SendStreamingMessageAsync(
        SendMessageRequest request, A2ARequestContext? requestContext, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var activity = A2ADiagnostics.Source.StartActivity("A2AServer.SendStreamingMessage", ActivityKind.Internal);
        A2ADiagnostics.RequestCount.Add(1);

        RequestContext? context = null;
        ServerExecution? execution = null;
        int eventCount = 0;

        try
        {
            if (!_options.SupportsStreaming)
            {
                throw new A2AException(
                    "Streaming is not supported by this agent.",
                    A2AErrorCode.UnsupportedOperation);
            }

            ValidateMessage(request.Message);
            context = await ResolveContextAsync(request, streamingResponse: true, requestContext, cancellationToken).ConfigureAwait(false);
            TagActivity(activity, context);
            GuardTerminalState(context);

            execution = StartExecution(context, detachedLifetime: true, cancelHandler: false, cancellationToken);
        }
        catch (Exception ex)
        {
            A2ADiagnostics.ErrorCount.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RecordException(activity, ex);
            throw;
        }

        try
        {
            await using var responses = execution.ReadAllAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await responses.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    A2ADiagnostics.ErrorCount.Add(1);
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    RecordException(activity, ex);
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }
                var response = responses.Current;
                eventCount++;
                yield return response.Task is { } task
                    ? new StreamResponse { Task = task.WithHistoryTrimmedTo(context!.Configuration?.HistoryLength) }
                    : response;
            }
        }
        finally
        {
            A2ADiagnostics.StreamEventCount.Record(eventCount);

            execution.Detach();
        }
    }

    /// <inheritdoc />
    public virtual async Task<AgentTask> GetTaskAsync(
        GetTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (request.HistoryLength is { } hl && hl < 0)
        {
            throw new A2AException(
                $"Invalid historyLength: {hl}. Must be non-negative.",
                A2AErrorCode.InvalidParams);
        }

        if (GetTaskAuthorization(requestContext) is { } authorization)
        {
            await authorization.AuthorizeAsync(request.Id, A2ATaskOperation.Get, cancellationToken).ConfigureAwait(false);
        }
        var task = await _taskStore.GetTaskAsync(request.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new A2AException($"Task '{request.Id}' not found.", A2AErrorCode.TaskNotFound);

        return task.WithHistoryTrimmedTo(request.HistoryLength);
    }

    /// <inheritdoc />
    public virtual async Task<ListTasksResponse> ListTasksAsync(
        ListTasksRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        // JSON-RPC rejects these before the store. REST passes the query value
        // through, and gRPC keeps an explicit page_size, including 0. Reject
        // pageSize outside 1..100 and a negative historyLength here.
        if (request.PageSize is { } ps && (ps <= 0 || ps > 100))
        {
            throw new A2AException(
                $"Invalid pageSize: {ps}. Must be between 1 and 100.",
                A2AErrorCode.InvalidParams);
        }

        if (request.HistoryLength is { } hl && hl < 0)
        {
            throw new A2AException(
                $"Invalid historyLength: {hl}. Must be non-negative.",
                A2AErrorCode.InvalidParams);
        }

        return GetTaskAuthorization(requestContext) is { } authorization
            ? await authorization.ListTasksAsync(_taskStore, request, cancellationToken).ConfigureAwait(false)
            : await _taskStore.ListTasksAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<AgentTask> CancelTaskAsync(
        CancelTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        using var activity = A2ADiagnostics.Source.StartActivity("A2AServer.CancelTask", ActivityKind.Internal);
        activity?.SetTag("a2a.task.id", request.Id);

        var authorization = GetTaskAuthorization(requestContext);
        if (authorization is not null)
        {
            await authorization.AuthorizeAsync(request.Id, A2ATaskOperation.Cancel, cancellationToken).ConfigureAwait(false);
        }
        var task = await _taskStore.GetTaskAsync(request.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new A2AException($"Task '{request.Id}' not found.", A2AErrorCode.TaskNotFound);

        if (task.Status.State.IsTerminal())
        {
            throw new A2AException("Task is already in a terminal state.", A2AErrorCode.TaskNotCancelable);
        }

        ServerExecution[] running;
        lock (_executionGate)
        {
            running = _executions.Where(item => (item.DetachedLifetime || item.IsProactive) && item.TaskId == request.Id).ToArray();
        }
        await Task.WhenAll(running.Select(item => item.CancelAsync(cancelAdmission: true, cancellationToken))).ConfigureAwait(false);

        var context = new RequestContext
        {
            Message = task.History?.LastOrDefault() ?? new Message { Role = Role.User, MessageId = string.Empty, Parts = [] },
            Task = task,
            TaskId = task.Id,
            ContextId = task.ContextId,
            StreamingResponse = false,
            Metadata = request.Metadata,
            ExtensionActivation = requestContext,
            TaskAuthorization = authorization,
        };

        var execution = StartExecution(context, detachedLifetime: false, cancelHandler: true, cancellationToken);
        try
        {
            await foreach (var response in execution.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // The execution persists and publishes each event before exposing it here.
            }
        }
        catch
        {
            await execution.AbortAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return await _taskStore.GetTaskAsync(request.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new A2AException($"Task '{request.Id}' not found.", A2AErrorCode.TaskNotFound);
    }

    /// <inheritdoc />
    public virtual async IAsyncEnumerable<StreamResponse> SubscribeToTaskAsync(
        SubscribeToTaskRequest request,
        A2ARequestContext? requestContext,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var activity = A2ADiagnostics.Source.StartActivity("A2AServer.SubscribeToTask", ActivityKind.Internal);
        activity?.SetTag("a2a.task.id", request.Id);

        if (!_options.SupportsStreaming)
        {
            throw new A2AException(
                "Streaming is not supported by this agent.",
                A2AErrorCode.UnsupportedOperation);
        }

        if (GetTaskAuthorization(requestContext) is { } authorization)
        {
            await authorization.AuthorizeAsync(request.Id, A2ATaskOperation.Subscribe, cancellationToken).ConfigureAwait(false);
        }
        AgentTask currentTask;
        Channel<StreamResponse> channel;

        // Atomic: read task state + register subscriber channel under per-task lock.
        // Concurrent ApplyEventAsync calls block until the channel is registered,
        // guaranteeing no events are lost between snapshot and live stream.
        using (await _notifier.AcquireTaskLockAsync(request.Id, cancellationToken).ConfigureAwait(false))
        {
            currentTask = await _taskStore.GetTaskAsync(request.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new A2AException($"Task '{request.Id}' not found.", A2AErrorCode.TaskNotFound);

            if (currentTask.Status.State.IsTerminal())
            {
                throw new A2AException(
                    "Task is in a terminal state and cannot be subscribed to.",
                    A2AErrorCode.UnsupportedOperation);
            }

            channel = _notifier.CreateChannel(request.Id);
        }

        // First event MUST be current Task object (spec §3.1.6)
        yield return new StreamResponse { Task = currentTask };

        // Live events via channel (no catch-up needed — lock guarantees no gap)
        try
        {
            await foreach (var streamEvent in channel.Reader.ReadAllAsync(cancellationToken)
                .ConfigureAwait(false))
            {
                yield return streamEvent;
            }
        }
        finally
        {
            _notifier.RemoveChannel(request.Id, channel);
        }
    }

    /// <inheritdoc />
    public virtual async Task<TaskPushNotificationConfig> CreateTaskPushNotificationConfigAsync(
        TaskPushNotificationConfig config, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (GetTaskAuthorization(requestContext) is { } authorization)
        {
            await authorization.AuthorizeAsync(config.TaskId ?? string.Empty, A2ATaskOperation.CreatePushNotificationConfig, cancellationToken).ConfigureAwait(false);
        }
        return await PushNotifications.CreateAsync(config, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<TaskPushNotificationConfig> GetTaskPushNotificationConfigAsync(
        GetTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (GetTaskAuthorization(requestContext) is { } authorization)
        {
            await authorization.AuthorizeAsync(request.TaskId, A2ATaskOperation.GetPushNotificationConfig, cancellationToken).ConfigureAwait(false);
        }
        return await PushNotifications.GetAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<ListTaskPushNotificationConfigsResponse> ListTaskPushNotificationConfigsAsync(
        ListTaskPushNotificationConfigsRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (GetTaskAuthorization(requestContext) is { } authorization)
        {
            await authorization.AuthorizeAsync(request.TaskId, A2ATaskOperation.ListPushNotificationConfigs, cancellationToken).ConfigureAwait(false);
        }
        return await PushNotifications.ListAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task DeleteTaskPushNotificationConfigAsync(
        DeleteTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (GetTaskAuthorization(requestContext) is { } authorization)
        {
            await authorization.AuthorizeAsync(request.TaskId, A2ATaskOperation.DeletePushNotificationConfig, cancellationToken).ConfigureAwait(false);
        }
        await PushNotifications.DeleteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual Task<AgentCard> GetExtendedAgentCardAsync(
        GetExtendedAgentCardRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        if (_options.SupportsExtendedAgentCard)
        {
            throw new A2AException("Extended agent card not configured.", A2AErrorCode.ExtendedAgentCardNotConfigured);
        }

        throw new A2AException("Extended agent card not supported.", A2AErrorCode.UnsupportedOperation);
    }

    // ─── Private Helpers ───

    private ITaskAuthorization? GetTaskAuthorization(A2ARequestContext? requestContext) =>
        _options.TaskAuthorizationFactory is { } factory
            ? factory(requestContext) ?? throw new InvalidOperationException("The configured task authorization factory returned no policy.")
            : null;

    /// <summary>
    /// Attempts to transition a task to <see cref="TaskState.Failed"/> after a background
    /// processing error. Guards against overwriting an already-terminal state.
    /// </summary>
    /// <param name="context">The request context identifying the task to transition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="admissionCancellationToken">Cancels pending push admission without interrupting persistence.</param>
    private async Task TryTransitionToFailedAsync(RequestContext context, CancellationToken cancellationToken,
        CancellationToken admissionCancellationToken)
    {
        try
        {
            var task = await _taskStore.GetTaskAsync(context.TaskId, cancellationToken).ConfigureAwait(false);
            if (task is not null && !task.Status.State.IsTerminal())
            {
                await ApplyEventAsync(new StreamResponse
                {
                    StatusUpdate = new TaskStatusUpdateEvent
                    {
                        TaskId = context.TaskId,
                        ContextId = context.ContextId,
                        Status = new TaskStatus
                        {
                            State = TaskState.Failed,
                            Timestamp = DateTimeOffset.UtcNow,
                        },
                    },
                }, context, cancellationToken, admissionCancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception innerEx)
        {
            _logger.FailedToMarkTaskAsFailed(innerEx, context.TaskId);
        }
    }

    private async Task<RequestContext> ResolveContextAsync(
        SendMessageRequest request, bool streamingResponse, A2ARequestContext? requestContext,
        CancellationToken cancellationToken)
    {
        if (request.Configuration?.HistoryLength is < 0)
        {
            throw new A2AException("History length must be non-negative.", A2AErrorCode.InvalidParams);
        }
        if (request.Configuration?.TaskPushNotificationConfig is not null)
        {
            PushNotifications.EnsureEnabled();
        }
        var authorization = GetTaskAuthorization(requestContext);
        AgentTask? existingTask = null;
        var taskId = request.Message.TaskId;
        var contextId = request.Message.ContextId;

        if (!string.IsNullOrEmpty(taskId))
        {
            if (authorization is not null)
            {
                await authorization.AuthorizeAsync(taskId, A2ATaskOperation.Continue, cancellationToken).ConfigureAwait(false);
            }
            existingTask = await _taskStore.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false)
                ?? throw new A2AException($"Task '{taskId}' not found.", A2AErrorCode.TaskNotFound);
            if (contextId is not null &&
                !string.Equals(contextId, existingTask.ContextId, StringComparison.Ordinal))
            {
                throw new A2AException(
                    $"Context '{contextId}' does not match task '{taskId}'.",
                    A2AErrorCode.InvalidParams);
            }
            contextId ??= existingTask.ContextId;
        }

        var context = new RequestContext
        {
            Message = request.Message,
            Task = existingTask,
            TaskId = string.IsNullOrEmpty(taskId) ? Guid.NewGuid().ToString("N") : taskId,
            ContextId = contextId ?? Guid.NewGuid().ToString("N"),
            ClientProvidedContextId = contextId is not null,
            StreamingResponse = streamingResponse,
            ExtensionActivation = requestContext,
            TaskAuthorization = authorization,
            Configuration = request.Configuration,
            Metadata = request.Metadata,
        };
        if (existingTask is null && authorization is not null)
        {
            await authorization.OnTaskCreatedAsync(context.TaskId, cancellationToken).ConfigureAwait(false);
        }
        if (request.Configuration?.TaskPushNotificationConfig is { } config)
        {
            if (authorization is not null)
            {
                await authorization.AuthorizeAsync(context.TaskId, A2ATaskOperation.CreatePushNotificationConfig, cancellationToken).ConfigureAwait(false);
            }
            context.PushNotifications = await PushNotifications.PrepareInlineAsync(
                config, context.TaskId, cancellationToken).ConfigureAwait(false);
        }
        return context;
    }

    private void ValidateMessage(Message message)
    {
        if (message.Role != Role.User)
        {
            throw new A2AException("Client messages must have role ROLE_USER.", A2AErrorCode.InvalidParams);
        }

        if (_options.SupportedInputModes.Count == 0)
        {
            return;
        }

        foreach (var part in message.Parts)
        {
            if (part.MediaType is { } mediaType &&
                !_options.SupportedInputModes.Any(mode => MediaTypeMatches(mode, mediaType)))
            {
                throw new A2AException(
                    $"Content type '{mediaType}' is not supported.",
                    A2AErrorCode.ContentTypeNotSupported);
            }
        }
    }

    private static bool MediaTypeMatches(string supported, string actual)
    {
        if (!MediaTypeHeaderValue.TryParse(supported, out var supportedHeader) ||
            !MediaTypeHeaderValue.TryParse(actual, out var actualHeader) ||
            supportedHeader.MediaType is not { } supportedMediaType ||
            actualHeader.MediaType is not { } actualMediaType ||
            actualMediaType.Contains('*'))
        {
            return false;
        }

        if (string.Equals(supportedMediaType, actualMediaType, StringComparison.OrdinalIgnoreCase) ||
            supportedMediaType == "*/*")
        {
            return true;
        }

        var slash = supportedMediaType.IndexOf('/');
        return slash > 0 &&
            supportedMediaType.AsSpan(slash + 1).SequenceEqual("*") &&
            actualMediaType.StartsWith(supportedMediaType.AsSpan(0, slash + 1), StringComparison.OrdinalIgnoreCase);
    }

    private static void GuardTerminalState(RequestContext context)
    {
        if (context.Task is not null && context.Task.Status.State.IsTerminal())
        {
            throw new A2AException(
                "Task is in a terminal state and cannot accept messages.",
                A2AErrorCode.UnsupportedOperation);
        }
    }

    private async Task<bool> ApplyEventAsync(
        StreamResponse response, RequestContext context, CancellationToken cancellationToken,
        CancellationToken admissionCancellationToken = default)
    {
        var progress = context.ContinuationProgress;
        if (progress is not null)
        {
            ValidateContinuationEvent(response, context);
            progress.FailureKind = TaskContinuationFailureKind.TaskStore;
        }
        PushNotificationBatch? pushBatch = null;
        using (await _notifier.AcquireTaskLockAsync(context.TaskId, cancellationToken).ConfigureAwait(false))
        {
            var currentTask = await _taskStore.GetTaskAsync(context.TaskId, cancellationToken)
                .ConfigureAwait(false);

            if (progress is not null)
            {
                if (currentTask is null)
                {
                    throw progress.Error(TaskContinuationFailureKind.TaskNotFound, "The continuation task no longer exists.");
                }
                progress.FailureKind = TaskContinuationFailureKind.Projection;
            }
            // First persisted terminal state wins (issue #401). Callers such as
            // CancelTaskAsync and TryTransitionToFailedAsync check IsTerminal before
            // taking the lock, but a concurrent writer can persist a terminal state in
            // that window. This re-check under the lock is the atomic enforcement that
            // stops any forced terminal writer from overwriting an already-terminal
            // state with a different one, for every writer that funnels through here.
            var proposedState = response.StatusUpdate?.Status.State ?? response.Task?.Status.State;
            if (currentTask is not null
                && currentTask.Status.State.IsTerminal()
                && proposedState is { } state
                && state != currentTask.Status.State)
            {
                if (progress is not null)
                {
                    throw progress.Error(TaskContinuationFailureKind.NonContinuableTask,
                        "The continuation cannot change an already-terminal task state.");
                }
                return false;
            }

            var updatedTask = TaskProjection.Apply(currentTask, response);

            // Message-only responses with no existing task have nothing to persist.
            if (updatedTask is null)
            {
                _notifier.Notify(context.TaskId, response);
                return true;
            }

            if (currentTask is null)
            {
                A2ADiagnostics.TaskCreatedCount.Add(1);
            }

            IReadOnlyList<PushNotificationConfigSnapshot> configurations = [];
            if (_pushNotifications is not null &&
                currentTask is not null)
            {
                if (progress is not null)
                {
                    progress.FailureKind = TaskContinuationFailureKind.PushNotificationStore;
                }
                configurations = await _pushNotifications.ReadConfigurationsAsync(context.TaskId, cancellationToken).ConfigureAwait(false);
            }
            if (progress is not null)
            {
                progress.FailureKind = TaskContinuationFailureKind.TaskStore;
            }
            await _taskStore.SaveTaskAsync(context.TaskId, updatedTask, cancellationToken)
                .ConfigureAwait(false);

            if (progress is not null)
            {
                progress.PersistedEventCount++;
                progress.Task = updatedTask;
                progress.FailureKind = TaskContinuationFailureKind.Projection;
            }
            if (_pushNotifications is not null)
            {
                pushBatch = await _pushNotifications.SnapshotAsync(context, response, configurations, cancellationToken).ConfigureAwait(false);
            }
            _notifier.Notify(context.TaskId, response);
        }
        if (_pushNotifications is not null)
        {
            if (progress is not null)
            {
                progress.FailureKind = TaskContinuationFailureKind.PushAdmission;
            }
            int accepted = await _pushNotifications.EnqueueAsync(pushBatch,
                progress, admissionCancellationToken).ConfigureAwait(false);
            if (progress is not null && accepted == 0)
            {
                throw progress.Error(TaskContinuationFailureKind.PushAdmission,
                    "The event was persisted, but no active push registration accepted it.");
            }
        }
        return true;
    }

    /// <summary>
    /// Reads events until the first Task event, returns it immediately, and drains
    /// remaining events in the background. Message responses are returned normally
    /// (return-immediately has no effect on Message responses per spec).
    /// </summary>
    /// <param name="execution">The owned producer and event publication lifetime.</param>
    /// <param name="context">The request context for the current operation.</param>
    /// <param name="cancellationToken">Token for cancelling the initial read.</param>
    private async Task<SendMessageResponse> MaterializeReturnImmediatelyResponseAsync(
        ServerExecution execution, RequestContext context, CancellationToken cancellationToken)
    {
        SendMessageResponse? result = null;

        await foreach (var response in execution.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (result is null)
            {
                if (response.Task is not null)
                {
                    result = new SendMessageResponse { Task = response.Task };
                    break; // Return immediately with first Task event
                }

                if (response.Message is not null)
                {
                    // Message response — returnImmediately has no effect, drain normally
                    result = new SendMessageResponse { Message = response.Message };
                }
            }
        }

        if (result?.Task is not null)
        {
            execution.Detach();

            // Re-fetch from store to return the current persisted state
            result.Task = await _taskStore.GetTaskAsync(context.TaskId, CancellationToken.None).ConfigureAwait(false)
                ?? throw new A2AException($"Task '{context.TaskId}' not found after processing.", A2AErrorCode.TaskNotFound);
            result.Task = result.Task.WithHistoryTrimmedTo(context.Configuration?.HistoryLength);

            return result;
        }

        return result ?? throw new A2AException(
            "Agent handler did not produce any response events.",
            A2AErrorCode.InvalidAgentResponse);
    }

    private async Task<SendMessageResponse> MaterializeResponseAsync(
        ServerExecution execution, RequestContext context, CancellationToken cancellationToken)
    {
        SendMessageResponse? result = null;
        bool appliedTaskUpdate = false;

        await foreach (var response in execution.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            appliedTaskUpdate |= response.StatusUpdate is not null || response.ArtifactUpdate is not null;

            // Capture the first Task or Message as the synchronous response
            if (result is null)
            {
                if (response.Task is not null)
                {
                    result = new SendMessageResponse { Task = response.Task };
                }
                else if (response.Message is not null)
                {
                    result = new SendMessageResponse { Message = response.Message };
                }
            }
        }

        // Re-fetch the projected task to ensure the response reflects
        // all persisted events, not a stale snapshot.
        if (result?.Task is not null)
        {
            result.Task = await _taskStore.GetTaskAsync(context.TaskId, cancellationToken).ConfigureAwait(false)
                ?? throw new A2AException($"Task '{context.TaskId}' not found after processing.", A2AErrorCode.TaskNotFound);
            result.Task = result.Task.WithHistoryTrimmedTo(context.Configuration?.HistoryLength);
        }

        if (result is not null)
        {
            return result;
        }

        // A continuation may legitimately emit only status/artifact updates.
        // Those events are applied to the task store above, but they do not
        // themselves populate `result`. Return the persisted task instead of
        // reporting a completed continuation as an invalid agent response.
        if (appliedTaskUpdate)
        {
            var persistedTask = await _taskStore.GetTaskAsync(context.TaskId, cancellationToken).ConfigureAwait(false);
            if (persistedTask is not null)
            {
                return new SendMessageResponse
                {
                    Task = persistedTask.WithHistoryTrimmedTo(context.Configuration?.HistoryLength),
                };
            }
        }

        throw new A2AException(
            "Agent handler did not produce any response events.",
            A2AErrorCode.InvalidAgentResponse);
    }

    private static void TagActivity(Activity? activity, RequestContext context)
    {
        activity?.SetTag("a2a.task.id", context.TaskId);
        activity?.SetTag("a2a.context.id", context.ContextId);
        activity?.SetTag("a2a.is_continuation", context.IsContinuation);
        activity?.SetTag("a2a.streaming_response", context.StreamingResponse);
    }

    private static void RecordException(Activity? activity, Exception ex)
    {
        if (activity is null)
        {
            return;
        }

        var tags = new ActivityTagsCollection
        {
            { "exception.type", ex.GetType().FullName },
            { "exception.message", ex.Message },
        };

        activity.AddEvent(new ActivityEvent("exception", tags: tags));
    }
}
