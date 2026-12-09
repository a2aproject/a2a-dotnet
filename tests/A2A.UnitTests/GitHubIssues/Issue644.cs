using Microsoft.Extensions.Logging.Abstractions;

namespace A2A.UnitTests.GitHubIssues;

public sealed class Issue644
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
