using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;

namespace A2A.UnitTests.Server;

public sealed partial class BlockingTaskCancellationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OverlappingCancellations_KeepStartupPendingUntilBothDecisionsFinish(
        bool abortFirst, bool acceptSecond)
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var store = new PausedRefreshStore(tasks, honorCancellation: true);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstRequest = new CancellationTokenSource();
        int cancellations = 0;
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                executionStarted.TrySetResult();
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, cancellationToken);
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                if (Interlocked.Increment(ref cancellations) == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                    throw new A2AException("not cancelable", A2AErrorCode.TaskNotCancelable);
                }
                secondEntered.TrySetResult();
                await releaseSecond.Task.WaitAsync(cancellationToken);
                if (!acceptSecond)
                {
                    throw new A2AException("not cancelable", A2AErrorCode.TaskNotCancelable);
                }
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(CancellationLifetimeRequest("continue"), null);
        Task<AgentTask>? first = null;
        Task<AgentTask>? second = null;
        try
        {
            await store.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null, firstRequest.Token);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (abortFirst)
            {
                await firstRequest.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                releaseFirst.TrySetResult();
                var rejected = await Assert.ThrowsAsync<A2AException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(A2AErrorCode.TaskNotCancelable, rejected.ErrorCode);
            }
            store.ReleaseRefresh.TrySetResult();

            await Assert.ThrowsAsync<TimeoutException>(() => executionStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(200)));
            Assert.False(sending.IsCompleted);
            Assert.False(second.IsCompleted);
            releaseSecond.TrySetResult();
            if (acceptSecond)
            {
                Assert.Equal(TaskState.Canceled, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Status.State);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(executionStarted.Task.IsCompleted);
                Assert.Equal(TaskState.Canceled, (await tasks.GetTaskAsync("task"))!.Status.State);
            }
            else
            {
                var rejected = await Assert.ThrowsAsync<A2AException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(A2AErrorCode.TaskNotCancelable, rejected.ErrorCode);
                Assert.Equal(TaskState.InputRequired, (await sending.WaitAsync(TimeSpan.FromSeconds(5))).Task!.Status.State);
                Assert.True(executionStarted.Task.IsCompleted);
            }
            Assert.Equal(2, Volatile.Read(ref cancellations));
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            store.ReleaseRefresh.TrySetResult();
            await firstRequest.CancelAsync();
            await Task.WhenAll(sending, (Task?)first ?? Task.CompletedTask, (Task?)second ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("reject")]
    [InlineData("abort")]
    public async Task OverlappingCancellations_AllowLateDecisionsAfterAnotherCancellationRetiresTheOwner(string secondOutcome)
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var store = new PausedRefreshStore(tasks, honorCancellation: true);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var secondRequest = new CancellationTokenSource();
        int cancellations = 0;
        var handler = new Handler
        {
            Execute = (context, events, cancellationToken) =>
            {
                executionStarted.TrySetResult();
                return events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, cancellationToken).AsTask();
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                if (Interlocked.Increment(ref cancellations) == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                }
                else
                {
                    secondEntered.TrySetResult();
                    await releaseSecond.Task.WaitAsync(cancellationToken);
                    if (secondOutcome == "reject")
                    {
                        throw new A2AException("not cancelable", A2AErrorCode.TaskNotCancelable);
                    }
                }
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        };
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(CancellationLifetimeRequest("owner"), null);
        Task<AgentTask>? first = null;
        Task<AgentTask>? second = null;
        Task<SendMessageResponse>? queued = null;
        try
        {
            await store.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null, secondRequest.Token);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queued = server.SendMessageAsync(CancellationLifetimeRequest("queued"), null);
            releaseFirst.TrySetResult();
            Assert.Equal(TaskState.Canceled, (await first.WaitAsync(TimeSpan.FromSeconds(5))).Status.State);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(executionStarted.Task.IsCompleted);
            Assert.False(second.IsCompleted);

            if (secondOutcome == "abort")
            {
                await secondRequest.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                releaseSecond.TrySetResult();
                if (secondOutcome == "reject")
                {
                    var rejected = await Assert.ThrowsAsync<A2AException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.Equal(A2AErrorCode.TaskNotCancelable, rejected.ErrorCode);
                }
                else
                {
                    Assert.Equal(TaskState.Canceled, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Status.State);
                }
            }
            var blocked = await Assert.ThrowsAsync<A2AException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(A2AErrorCode.UnsupportedOperation, blocked.ErrorCode);
            Assert.False(executionStarted.Task.IsCompleted);
            Assert.Equal(2, Volatile.Read(ref cancellations));
            Assert.Equal(TaskState.Canceled, (await tasks.GetTaskAsync("task"))!.Status.State);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            store.ReleaseRefresh.TrySetResult();
            await secondRequest.CancelAsync();
            await Task.WhenAll(sending, (Task?)first ?? Task.CompletedTask, (Task?)second ?? Task.CompletedTask,
                    (Task?)queued ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAroundGateHandoff_RetiresWithoutInvokingItsHandlerOrStrandingTheNextSend(
        bool acquireBeforeCancellation)
    {
        var tasks = new InMemoryTaskStore();
        await tasks.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var paused = acquireBeforeCancellation ? new PausedRefreshStore(tasks, honorCancellation: true) : null;
        ITaskStore store = paused is null ? tasks : paused;
        var notifier = new ChannelEventNotifier();
        using var owner = await notifier.AcquireTaskExecutionLockAsync("task", CancellationToken.None);
        using var request = new CancellationTokenSource();
        int cancelCalls = 0;
        CancellationToken nextToken = default;
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                nextToken = cancellationToken;
                await events.EnqueueStatusUpdateAsync(new TaskStatusUpdateEvent
                {
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = TaskState.InputRequired },
                }, cancellationToken);
            },
            Cancel = async (context, events, cancellationToken) =>
            {
                Interlocked.Increment(ref cancelCalls);
                await new TaskUpdater(events, context.TaskId, context.ContextId)
                    .CancelAsync(cancellationToken: cancellationToken);
            },
        };
        await using var server = new A2AServer(handler, store, notifier,
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var canceling = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null, request.Token);
        Task<SendMessageResponse>? sending = null;
        try
        {
            if (paused is not null)
            {
                owner.Dispose();
                await paused.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            await request.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceling.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, Volatile.Read(ref cancelCalls));

            sending = server.SendMessageAsync(CancellationLifetimeRequest("next"), null);
            owner.Dispose();
            var response = await sending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TaskState.InputRequired, response.Task!.Status.State);
            Assert.False(nextToken.IsCancellationRequested);
            Assert.Equal(0, Volatile.Read(ref cancelCalls));
        }
        finally
        {
            owner.Dispose();
            paused?.ReleaseRefresh.TrySetResult();
            await request.CancelAsync();
            await Task.WhenAll(canceling, (Task?)sending ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_WithActiveAndQueuedCancellations_RetainsOwnershipUntilCleanupFinishes(
        bool expireDeadline)
    {
        var store = new InMemoryTaskStore();
        await store.SaveTaskAsync("task", new AgentTask
        {
            Id = "task",
            ContextId = "context",
            Status = new TaskStatus { State = TaskState.Working },
        });
        var ownerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerCleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerCleanupFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOwnerCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCleanupFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancelCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedProducerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ownerStop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        using var probeCancellation = new CancellationTokenSource();
        int cancelCalls = 0;
        var handler = new Handler
        {
            Execute = async (context, events, cancellationToken) =>
            {
                if (context.Message.MessageId == "owner")
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ownerStop.Token, cancellationToken);
                    ownerStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
                    }
                    catch (OperationCanceledException) when (linked.IsCancellationRequested)
                    {
                        ownerCleanupEntered.TrySetResult();
                        await releaseOwnerCleanup.Task;
                        ownerCleanupFinished.TrySetResult();
                    }
                }
                else
                {
                    queuedProducerStarted.TrySetResult();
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
                if (Interlocked.Increment(ref cancelCalls) != 1)
                {
                    Assert.Fail("Queued cancellation must not invoke its handler during shutdown.");
                }
                await events.EnqueueMessageAsync(new Message
                {
                    MessageId = "cancel-started",
                    TaskId = context.TaskId,
                    ContextId = context.ContextId,
                    Role = Role.Agent,
                    Parts = [Part.FromText("canceling")],
                }, cancellationToken);
                await ownerStop.CancelAsync();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    cancelCleanupEntered.TrySetResult();
                    Assert.True(ownerCleanupFinished.Task.IsCompleted);
                    await releaseCancelCleanup.Task;
                    if (expireDeadline)
                    {
                        await Assert.ThrowsAsync<ChannelClosedException>(() => events.EnqueueStatusUpdateAsync(new()
                        {
                            TaskId = context.TaskId,
                            ContextId = context.ContextId,
                            Status = new() { State = TaskState.Canceled },
                        }, CancellationToken.None).AsTask());
                    }
                    cancelCleanupFinished.TrySetResult();
                }
            },
        };
        var notifier = new ChannelEventNotifier();
        var channel = notifier.CreateChannel("task");
        await using var server = new A2AServer(handler, store, notifier,
            NullLogger<A2AServer>.Instance, new A2AServerOptions { AutoAppendHistory = false });
        var sending = server.SendMessageAsync(CancellationLifetimeRequest("owner"), null);
        Task<AgentTask>? activeCancel = null;
        Task<AgentTask>? queuedCancel = null;
        Task<SendMessageResponse>? queuedSend = null;
        Task? stopping = null;
        Task<IDisposable>? probe = null;
        try
        {
            await ownerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            activeCancel = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            await ownerCleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(channel.Reader.TryRead(out _));
            releaseOwnerCleanup.TrySetResult();
            Assert.Equal(TaskState.InputRequired, (await sending.WaitAsync(TimeSpan.FromSeconds(5))).Task!.Status.State);
            Assert.Equal(TaskState.InputRequired,
                (await channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).StatusUpdate!.Status.State);
            Assert.Equal("cancel-started",
                (await channel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Message!.MessageId);
            queuedCancel = server.CancelTaskAsync(new CancelTaskRequest { Id = "task" }, null);
            queuedSend = server.SendMessageAsync(CancellationLifetimeRequest("queued"), null);

            stopping = server.StopAsync(deadline.Token);
            await cancelCleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedCancel.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedSend.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(stopping.IsCompleted);
            probe = notifier.AcquireTaskExecutionLockAsync("task", probeCancellation.Token);
            if (expireDeadline)
            {
                await deadline.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            await Assert.ThrowsAsync<TimeoutException>(() => probe.WaitAsync(TimeSpan.FromMilliseconds(200)));
            Assert.False(cancelCleanupFinished.Task.IsCompleted);
            releaseCancelCleanup.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeCancel.WaitAsync(TimeSpan.FromSeconds(5)));
            if (!expireDeadline)
            {
                await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            }
            using var lease = await probe.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(cancelCleanupFinished.Task.IsCompleted);
            Assert.False(queuedProducerStarted.Task.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref cancelCalls));
            Assert.Equal(TaskState.InputRequired, (await store.GetTaskAsync("task"))!.Status.State);
        }
        finally
        {
            releaseOwnerCleanup.TrySetResult();
            releaseCancelCleanup.TrySetResult();
            await ownerStop.CancelAsync();
            await deadline.CancelAsync();
            await probeCancellation.CancelAsync();
            if (probe is not null)
            {
                try
                {
                    (await probe).Dispose();
                }
                catch (OperationCanceledException)
                {
                }
            }
            await Task.WhenAll(sending, (Task?)activeCancel ?? Task.CompletedTask, (Task?)queuedCancel ?? Task.CompletedTask,
                    (Task?)queuedSend ?? Task.CompletedTask, stopping ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            notifier.RemoveChannel("task", channel);
        }
    }
}
