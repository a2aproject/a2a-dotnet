using Microsoft.Extensions.Logging.Abstractions;

namespace A2A.UnitTests.Server;

public sealed partial class BlockingTaskCancellationTests
{
    [Theory]
    [InlineData(null, TaskState.Canceled, 0)]
    [InlineData(false, TaskState.Canceled, 0)]
    [InlineData(false, TaskState.Completed, 0)]
    [InlineData(false, TaskState.Canceled, 32)]
    public async Task BlockingSend_CancelHandlerCanInterruptExecutionWithoutOverwritingItsTerminalState(
        bool? returnImmediately, TaskState terminalState, int cancellationEventCount)
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
                started.TrySetResult();
                var state = TaskState.Completed;
                try
                {
                    await release.Task.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    state = terminalState;
                }
                Assert.DoesNotContain((await store.GetTaskAsync(context.TaskId, cancellationToken))!.History ?? [],
                    message => message.MessageId.StartsWith("cancel-", StringComparison.Ordinal));
                await events.EnqueueTaskAsync(new AgentTask
                {
                    Id = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = state },
                }, CancellationToken.None);
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                for (int i = 0; i < cancellationEventCount; i++)
                {
                    await events.EnqueueMessageAsync(new Message
                    {
                        MessageId = $"cancel-{i}",
                        TaskId = context.TaskId,
                        ContextId = context.ContextId,
                        Role = Role.Agent,
                        Parts = [Part.FromText("canceling")],
                    }, cancellationToken);
                }
                cancelCalled.TrySetResult();
                await stop.CancelAsync();
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance);
        var sending = server.SendMessageAsync(new SendMessageRequest
        {
            Message = new Message
            {
                MessageId = "continue",
                TaskId = "task",
                Role = Role.User,
                Parts = [Part.FromText("continue")],
            },
            Configuration = returnImmediately is { } value
                ? new SendMessageConfiguration { ReturnImmediately = value }
                : null,
        }, null);
        Task<AgentTask>? canceling = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);

            await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var canceled = await canceling.WaitAsync(TimeSpan.FromSeconds(5));
            var response = await sending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(release.Task.IsCompleted);
            Assert.Equal(terminalState, canceled.Status.State);
            Assert.Equal(terminalState, response.Task!.Status.State);
            Assert.Equal(terminalState, (await store.GetTaskAsync("task"))!.Status.State);
            if (cancellationEventCount > 0)
            {
                Assert.Equal(Enumerable.Range(0, cancellationEventCount).Select(i => $"cancel-{i}"),
                    canceled.History!.Select(message => message.MessageId));
            }
        }
        finally
        {
            release.TrySetResult();
            try
            {
                await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (A2AException)
            {
                // A regressed implementation rejects cancellation after the cleanup release.
            }
        }
    }

    [Fact]
    public async Task BlockingSend_CancelHandlerFailureSurfacesBeforeExecutionFinishesAndDoesNotLeakTheGate()
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new InvalidOperationException("cancel handler failed");
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                await events.EnqueueTaskAsync(new AgentTask
                {
                    Id = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, cancellationToken);
            },
            Cancel = (_, _, _) => throw expected,
        };
        var notifier = new ChannelEventNotifier();
        await using var server = new A2AServer(handler, store, notifier, NullLogger<A2AServer>.Instance);
        var sending = server.SendMessageAsync(new SendMessageRequest
        {
            Message = new Message
            {
                MessageId = "continue",
                TaskId = "task",
                Role = Role.User,
                Parts = [Part.FromText("continue")],
            },
        }, null);
        Task<AgentTask>? canceling = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                canceling.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Same(expected, error);
            Assert.False(release.Task.IsCompleted);
            Assert.False(sending.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var lease = await notifier.AcquireTaskExecutionLockAsync("task", timeout.Token);
    }

    [Fact]
    public async Task QueuedSend_CannotDelayCancellationWhenOnlyTheCancelHandlerEmitsATerminalState()
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? activeStop = null;
        int executionCount = 0;
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                using var stop = new CancellationTokenSource();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
                activeStop = stop;
                Interlocked.Increment(ref executionCount);
                started.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    // This execution leaves the terminal transition to the cancel handler.
                }
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, CancellationToken.None);
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                await activeStop!.CancelAsync();
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance);
        SendMessageRequest Request(string id) => new()
        {
            Message = new Message
            {
                MessageId = id,
                TaskId = "task",
                Role = Role.User,
                Parts = [Part.FromText("continue")],
            },
        };
        var first = server.SendMessageAsync(Request("first"), null);
        Task<SendMessageResponse>? second = null;
        Task<AgentTask>? canceling = null;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = server.SendMessageAsync(Request("second"), null);
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);

            var canceled = await canceling.WaitAsync(TimeSpan.FromSeconds(5));
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            var rejected = await Assert.ThrowsAsync<A2AException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Equal(A2AErrorCode.UnsupportedOperation, rejected.ErrorCode);
            Assert.Equal(TaskState.Canceled, canceled.Status.State);
            Assert.Equal(1, executionCount);
            Assert.False(release.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, (Task?)second ?? Task.CompletedTask, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringContextRefresh_PreventsTheBlockingHandlerFromStarting(bool honorCancellation)
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var store = new PausedRefreshStore(tasks, honorCancellation);
        var cancelCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? activeStop = null;
        bool executed = false;
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                executed = true;
                using var stop = new CancellationTokenSource();
                activeStop = stop;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
                try
                {
                    await releaseWork.Task.WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    // Cancellation must also reach work that has not installed its own source yet.
                }
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, CancellationToken.None);
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                if (activeStop is { } stop)
                {
                    await stop.CancelAsync();
                }
                cancelCalled.TrySetResult();
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(new SendMessageRequest
        {
            Message = new Message
            {
                MessageId = "continue",
                TaskId = "task",
                Role = Role.User,
                Parts = [Part.FromText("continue")],
            },
        }, null);
        Task<AgentTask>? canceling = null;
        try
        {
            await store.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            store.ReleaseRefresh.TrySetResult();

            var canceled = await canceling.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(executed);
            Assert.Equal(TaskState.Canceled, canceled.Status.State);
            Assert.Equal(TaskState.Canceled, (await tasks.GetTaskAsync("task"))!.Status.State);
        }
        finally
        {
            store.ReleaseRefresh.TrySetResult();
            releaseWork.TrySetResult();
            await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Fact]
    public async Task CancellationDuringHandlerStartup_PreservesCanceledCleanupForBothOperations()
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var store = new PausedPublicationStore(tasks);
        using var request = new CancellationTokenSource();
        using var releaseStartup = new ManualResetEventSlim();
        var cancelCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new PausedStartupHandler(new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.Working },
                }, cancellationToken);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await new TaskUpdater(events, context.TaskId, context.ContextId)
                        .CancelAsync(cancellationToken: CancellationToken.None);
                }
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                cancelCalled.TrySetResult();
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        }, releaseStartup);
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(new SendMessageRequest
        {
            Message = new Message
            {
                MessageId = "continue",
                TaskId = "task",
                Role = Role.User,
                Parts = [Part.FromText("continue")],
            },
        }, null, request.Token);
        Task<AgentTask>? canceling = null;
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await store.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(handler.ExecutionToken.IsCancellationRequested);
            Assert.False(request.IsCancellationRequested);
            store.ReleaseSave.TrySetResult();
            releaseStartup.Set();

            Assert.Equal(TaskState.Canceled, (await canceling.WaitAsync(TimeSpan.FromSeconds(5))).Status.State);
            Assert.Equal(TaskState.Canceled, (await sending.WaitAsync(TimeSpan.FromSeconds(5))).Task!.Status.State);
        }
        finally
        {
            store.ReleaseSave.TrySetResult();
            releaseStartup.Set();
            await request.CancelAsync();
            await Task.WhenAll(sending, (Task?)canceling ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private sealed class PausedPublicationStore(ITaskStore inner) : ITaskStore
    {
        internal TaskCompletionSource SaveEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task SaveTaskAsync(string taskId, AgentTask task, CancellationToken cancellationToken = default)
        {
            if (task.Status.State == TaskState.Working)
            {
                SaveEntered.TrySetResult();
                await ReleaseSave.Task.WaitAsync(cancellationToken);
            }
            await inner.SaveTaskAsync(taskId, task, cancellationToken);
        }

        public Task<AgentTask?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            inner.GetTaskAsync(taskId, cancellationToken);
        public Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            inner.DeleteTaskAsync(taskId, cancellationToken);
        public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken = default) =>
            inner.ListTasksAsync(request, cancellationToken);
    }

    private sealed class PausedStartupHandler(IAgentHandler inner, ManualResetEventSlim release) : IAgentHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken ExecutionToken { get; private set; }

        public Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
        {
            ExecutionToken = cancellationToken;
            var running = inner.ExecuteAsync(context, eventQueue, cancellationToken);
            Entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5), CancellationToken.None))
            {
                throw new TimeoutException("Handler startup was not released.");
            }
            return running;
        }

        public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            inner.CancelAsync(context, eventQueue, cancellationToken);
    }

    private sealed class PausedRefreshStore(ITaskStore inner, bool honorCancellation) : ITaskStore
    {
        private int _reads;
        internal TaskCompletionSource RefreshEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseRefresh { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AgentTask?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
        {
            var snapshot = await inner.GetTaskAsync(taskId, cancellationToken);
            if (Interlocked.Increment(ref _reads) == 2)
            {
                RefreshEntered.TrySetResult();
                await ReleaseRefresh.Task.WaitAsync(honorCancellation ? cancellationToken : CancellationToken.None);
            }
            return snapshot;
        }

        public Task SaveTaskAsync(string taskId, AgentTask task, CancellationToken cancellationToken = default) =>
            inner.SaveTaskAsync(taskId, task, cancellationToken);
        public Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            inner.DeleteTaskAsync(taskId, cancellationToken);
        public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken = default) =>
            inner.ListTasksAsync(request, cancellationToken);
    }

    private sealed class Handler : IAgentHandler
    {
        public required Func<RequestContext, AgentEventQueue, CancellationToken, Task> Execute { get; init; }
        public required Func<RequestContext, AgentEventQueue, CancellationToken, Task> Cancel { get; init; }

        public Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            Execute(context, eventQueue, cancellationToken);

        public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            Cancel(context, eventQueue, cancellationToken);
    }
}
