using Microsoft.Extensions.Logging.Abstractions;

namespace A2A.UnitTests.Server;

public class TaskAuthorizationTests
{
    [Theory]
    [InlineData(A2ATaskOperation.Get)]
    [InlineData(A2ATaskOperation.Continue)]
    [InlineData(A2ATaskOperation.Cancel)]
    [InlineData(A2ATaskOperation.Subscribe)]
    [InlineData(A2ATaskOperation.CreatePushNotificationConfig)]
    [InlineData(A2ATaskOperation.GetPushNotificationConfig)]
    [InlineData(A2ATaskOperation.ListPushNotificationConfigs)]
    [InlineData(A2ATaskOperation.DeletePushNotificationConfig)]
    public async Task DeniedTask_DoesNotReachStorageOrExecution(A2ATaskOperation operation)
    {
        await using var server = CreateServer(new DenyPolicy(operation));

        var error = await Assert.ThrowsAsync<A2AException>(async () =>
        {
            switch (operation)
            {
                case A2ATaskOperation.Get:
                    await server.GetTaskAsync(new GetTaskRequest { Id = "private" }, null);
                    break;
                case A2ATaskOperation.Continue:
                    await server.SendMessageAsync(Message("private"), null);
                    break;
                case A2ATaskOperation.Cancel:
                    await server.CancelTaskAsync(new CancelTaskRequest { Id = "private" }, null);
                    break;
                case A2ATaskOperation.Subscribe:
                    await foreach (var _ in server.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = "private" }, null)) { }
                    break;
                case A2ATaskOperation.CreatePushNotificationConfig:
                    await server.CreateTaskPushNotificationConfigAsync(new TaskPushNotificationConfig { TaskId = "private" }, null);
                    break;
                case A2ATaskOperation.GetPushNotificationConfig:
                    await server.GetTaskPushNotificationConfigAsync(new GetTaskPushNotificationConfigRequest { TaskId = "private" }, null);
                    break;
                case A2ATaskOperation.ListPushNotificationConfigs:
                    await server.ListTaskPushNotificationConfigsAsync(new ListTaskPushNotificationConfigsRequest { TaskId = "private" }, null);
                    break;
                case A2ATaskOperation.DeletePushNotificationConfig:
                    await server.DeleteTaskPushNotificationConfigAsync(new DeleteTaskPushNotificationConfigRequest { TaskId = "private" }, null);
                    break;
            }
        });

        Assert.Equal(A2AErrorCode.TaskNotFound, error.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedMessage_StopsBeforeTaskCreationOrContinuation(bool continuing)
    {
        await using var server = CreateServer(new DenyPolicy());
        var error = await Assert.ThrowsAsync<A2AException>(async () =>
        {
            await foreach (var _ in server.SendStreamingMessageAsync(Message(continuing ? "private" : null), null)) { }
        });
        Assert.Equal(A2AErrorCode.TaskNotFound, error.ErrorCode);
    }

    [Fact]
    public async Task Listing_UsesPolicyInsteadOfUnscopedStore()
    {
        await using var server = CreateServer(new DenyPolicy());
        var response = await server.ListTasksAsync(new ListTasksRequest(), null);
        Assert.Empty(response.Tasks);
        Assert.Equal(0, response.TotalSize);
        Assert.Empty(response.NextPageToken);
    }

    [Fact]
    public async Task ConfiguredFactoryReturningNull_FailsClosed()
    {
        await using var server = new A2AServer(new UnreachableHandler(), new InMemoryTaskStore(),
            new ChannelEventNotifier(), NullLogger<A2AServer>.Instance,
            new A2AServerOptions { TaskAuthorizationFactory = _ => null! });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.GetTaskAsync(new GetTaskRequest { Id = "private" }, null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Execution_CapturesPolicyBeforeExecution_AndRetainsItWhenDetached(bool returnImmediately, bool continuing)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var policy = new OwnerPolicy("alice", owners);
        var caller = policy;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CapturingHandler(owners, started, release);
        var store = new InMemoryTaskStore();
        if (continuing)
        {
            owners.Add("private", "alice");
            await store.SaveTaskAsync("private", new AgentTask
            {
                Id = "private", ContextId = "context",
                Status = new TaskStatus { State = TaskState.InputRequired },
            });
        }
        await using var server = new A2AServer(handler, store, new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance, new A2AServerOptions { TaskAuthorizationFactory = _ => caller });
        var request = Message(continuing ? "private" : null);
        request.Configuration = new SendMessageConfiguration { ReturnImmediately = returnImmediately };

        var pending = server.SendMessageAsync(request, null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            caller = new OwnerPolicy("bob", owners);
        }
        finally
        {
            release.TrySetResult();
        }
        var response = await pending;
        Assert.Equal("alice", owners[response.Task!.Id]);
        Assert.Same(policy, handler.Authorization);
    }

    private static A2AServer CreateServer(ITaskAuthorization policy) =>
        new(new UnreachableHandler(), new UnreachableStore(), new ChannelEventNotifier(),
            NullLogger<A2AServer>.Instance,
            new A2AServerOptions { TaskAuthorizationFactory = _ => policy });

    private static SendMessageRequest Message(string? taskId) => new()
    {
        Message = new Message { Role = Role.User, TaskId = taskId, Parts = [Part.FromText("hello")] },
    };

    private sealed class DenyPolicy(A2ATaskOperation? expectedOperation = null) : ITaskAuthorization
    {
        public ValueTask OnTaskCreatedAsync(string taskId, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new A2AException("Task not found.", A2AErrorCode.TaskNotFound));

        public ValueTask AuthorizeAsync(string taskId, A2ATaskOperation operation, CancellationToken cancellationToken = default)
        {
            Assert.Equal("private", taskId);
            if (expectedOperation is not null)
            {
                Assert.Equal(expectedOperation, operation);
            }
            return ValueTask.FromException(new A2AException("Task not found.", A2AErrorCode.TaskNotFound));
        }

        public Task<ListTasksResponse> ListTasksAsync(ITaskStore taskStore, ListTasksRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListTasksResponse());
    }

    private sealed class UnreachableStore : ITaskStore
    {
        public Task<AgentTask?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Authorization must run before storage.");
        public Task SaveTaskAsync(string taskId, AgentTask task, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Authorization must run before storage.");
        public Task DeleteTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Authorization must run before storage.");
        public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Listing must be caller-scoped.");
    }

    private sealed class UnreachableHandler : IAgentHandler
    {
        public Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Authorization must run before execution.");
        public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Authorization must run before execution.");
    }

    private sealed class OwnerPolicy(string caller, Dictionary<string, string> owners) : ITaskAuthorization
    {
        public ValueTask OnTaskCreatedAsync(string taskId, CancellationToken cancellationToken = default)
        {
            owners.Add(taskId, caller);
            return ValueTask.CompletedTask;
        }
        public ValueTask AuthorizeAsync(string taskId, A2ATaskOperation operation, CancellationToken cancellationToken = default) =>
            owners.TryGetValue(taskId, out var owner) && owner == caller
                ? ValueTask.CompletedTask
                : ValueTask.FromException(new A2AException("Task not found.", A2AErrorCode.TaskNotFound));
        public Task<ListTasksResponse> ListTasksAsync(ITaskStore taskStore, ListTasksRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class CapturingHandler(Dictionary<string, string> owners, TaskCompletionSource started,
        TaskCompletionSource release) : IAgentHandler
    {
        public ITaskAuthorization? Authorization { get; private set; }
        public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
        {
            Assert.Equal("alice", owners[context.TaskId]);
            Authorization = context.TaskAuthorization;
            var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
            await updater.SubmitAsync(cancellationToken: cancellationToken);
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            await updater.CompleteAsync(cancellationToken: cancellationToken);
        }
        public Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
