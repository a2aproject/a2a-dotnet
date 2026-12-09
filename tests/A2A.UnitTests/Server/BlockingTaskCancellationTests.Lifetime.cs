using Microsoft.Extensions.Logging.Abstractions;

namespace A2A.UnitTests.Server;

public sealed partial class BlockingTaskCancellationTests
{
    [Fact]
    public async Task RejectedCancellationDuringInitialization_DoesNotAbortTheSend()
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var store = new PausedRefreshStore(tasks, honorCancellation: true);
        bool executed = false;
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                executed = true;
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, cancellationToken);
            },
            Cancel = (_, _, _) => throw new A2AException("not cancelable", A2AErrorCode.TaskNotCancelable),
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(CancellationLifetimeRequest("continue"), null);
        Task<AgentTask>? canceling = null;
        try
        {
            await store.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            var error = await Assert.ThrowsAsync<A2AException>(() => canceling.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(A2AErrorCode.TaskNotCancelable, error.ErrorCode);
            store.ReleaseRefresh.TrySetResult();

            var response = await sending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(executed);
            Assert.Equal(TaskState.InputRequired, response.Task!.Status.State);
            Assert.Equal(TaskState.InputRequired, (await tasks.GetTaskAsync("task"))!.Status.State);
        }
        finally
        {
            store.ReleaseRefresh.TrySetResult();
            await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task AbortedEarlyCancellation_RetainsTheGateUntilItsCleanupFinishes()
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondInterrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? activeStop = null;
        using var cancelRequest = new CancellationTokenSource();
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                using var stop = new CancellationTokenSource();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
                Volatile.Write(ref activeStop, stop);
                bool first = context.Message.MessageId == "first";
                (first ? firstStarted : secondStarted).TrySetResult();
                try
                {
                    await (first ? releaseFirst : releaseSecond).Task.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    if (!first)
                    {
                        secondInterrupted.TrySetResult();
                    }
                }
                finally
                {
                    if (first)
                    {
                        await releaseFirst.Task;
                    }
                    Interlocked.CompareExchange(ref activeStop, null, stop);
                }
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, CancellationToken.None);
            },
            Cancel = async (_, _, cancellationToken) =>
            {
                try
                {
                    cancelCalled.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    cleanupEntered.TrySetResult();
                    await releaseCleanup.Task;
                    if (Volatile.Read(ref activeStop) is { } stop)
                    {
                        await stop.CancelAsync();
                    }
                }
            },
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var first = server.SendMessageAsync(CancellationLifetimeRequest("first"), null);
        Task<SendMessageResponse>? second = null;
        Task<AgentTask>? canceling = null;
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = server.SendMessageAsync(CancellationLifetimeRequest("second"), null);
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null, cancelRequest.Token);
            await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancelRequest.CancelAsync();
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseFirst.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<TimeoutException>(() => secondStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(200)));
            Assert.False(second.IsCompleted);
            releaseCleanup.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceling.WaitAsync(TimeSpan.FromSeconds(5)));
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(secondInterrupted.Task.IsCompleted);
            releaseSecond.TrySetResult();
            Assert.Equal(TaskState.InputRequired, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Task!.Status.State);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            releaseCleanup.TrySetResult();
            await cancelRequest.CancelAsync();
            await Task.WhenAll(first, (Task?)second ?? Task.CompletedTask, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task AbortedAcceptedCancellation_DoesNotWaitForOwnerCleanupOrLeakTheGate()
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelRequest = new CancellationTokenSource();
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cleanupEntered.TrySetResult();
                    await releaseCleanup.Task;
                    await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                    {
                        TaskId = context.TaskId,
                        ContextId = context.ContextId,
                        Status = new TaskStatus { State = TaskState.InputRequired },
                    }, CancellationToken.None);
                }
            },
            Cancel = (context, events, cancellationToken) =>
                new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken).AsTask(),
        };
        var notifier = new ChannelEventNotifier();
        await using var server = new A2AServer(handler, store, notifier,
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(CancellationLifetimeRequest("continue"), null);
        Task<AgentTask>? canceling = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null, cancelRequest.Token);
            await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<TimeoutException>(() => canceling.WaitAsync(TimeSpan.FromMilliseconds(200)));
            await cancelRequest.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceling.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(releaseCleanup.Task.IsCompleted);
            Assert.False(sending.IsCompleted);
            releaseCleanup.TrySetResult();
            Assert.Equal(TaskState.InputRequired, (await sending.WaitAsync(TimeSpan.FromSeconds(5))).Task!.Status.State);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var lease = await notifier.AcquireTaskExecutionLockAsync("task", timeout.Token);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await cancelRequest.CancelAsync();
            await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedCancellation_SignalsTheSdkTokenAfterTheHandlerHasYielded(bool initializeOwnedSource)
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken executionToken = default;
        CancellationTokenSource? activeStop = null;
        async Task ExecuteAsync(RequestContext context, AgentEventQueue events, CancellationToken cancellationToken)
        {
            executionToken = cancellationToken;
            try
            {
                if (initializeOwnedSource)
                {
                    started.TrySetResult();
                    await releaseInitialization.Task.WaitAsync(cancellationToken);
                }
                using var stop = new CancellationTokenSource();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
                activeStop = stop;
                started.TrySetResult();
                await releaseWork.Task.WaitAsync(linked.Token);
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: CancellationToken.None);
            }
            finally
            {
                activeStop = null;
            }
        }
        IAgentHandler handler = initializeOwnedSource
            ? new Handler
            {
                Execute = ExecuteAsync,
                Cancel = async (context, events, cancellationToken) =>
                {
                    if (activeStop is { } stop)
                    {
                        await stop.CancelAsync();
                    }
                    await new TaskUpdater(events, context.TaskId, context.ContextId)
                        .CancelAsync(cancellationToken: cancellationToken);
                },
            }
            : new ExecuteOnlyHandler(ExecuteAsync);
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(CancellationLifetimeRequest("continue"), null);
        Task<AgentTask>? canceling = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            Assert.Equal(TaskState.Canceled, (await canceling.WaitAsync(TimeSpan.FromSeconds(5))).Status.State);
            Assert.Equal(TaskState.Canceled, (await sending.WaitAsync(TimeSpan.FromSeconds(5))).Task!.Status.State);
            Assert.True(executionToken.IsCancellationRequested);
            Assert.False(releaseInitialization.Task.IsCompleted);
            Assert.False(releaseWork.Task.IsCompleted);
        }
        finally
        {
            releaseInitialization.TrySetResult();
            releaseWork.TrySetResult();
            await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private static SendMessageRequest CancellationLifetimeRequest(string id) => new()
    {
        Message = new Message
        {
            MessageId = id,
            TaskId = "task",
            Role = Role.User,
            Parts = [Part.FromText("continue")],
        },
    };

    private sealed class ExecuteOnlyHandler(Func<RequestContext, AgentEventQueue, CancellationToken, Task> execute) : IAgentHandler
    {
        public Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            execute(context, eventQueue, cancellationToken);
    }
}
