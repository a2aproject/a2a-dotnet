using Microsoft.Extensions.Logging.Abstractions;

namespace A2A.UnitTests.GitHubIssues;

public sealed class Issue644
{
    [Theory]
    [InlineData(null, TaskState.Canceled)]
    [InlineData(false, TaskState.Canceled)]
    [InlineData(false, TaskState.Completed)]
    public async Task BlockingSend_CancelHandlerCanInterruptExecutionWithoutOverwritingItsTerminalState(
        bool? returnImmediately, TaskState terminalState)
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
                await events.EnqueueTaskAsync(new AgentTask
                {
                    Id = context.TaskId,
                    ContextId = context.ContextId,
                    Status = new TaskStatus { State = state },
                }, CancellationToken.None);
            },
            Cancel = async (context, events, cancellationToken) =>
            {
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
