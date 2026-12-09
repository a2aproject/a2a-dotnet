namespace A2A;

/// <summary>Host-defined authorization for one inbound request, with a captured trusted caller.</summary>
/// <remarks>
/// Implementations must not derive identity from client-supplied task, tenant, or metadata fields.
/// The server retains this instance through detached execution. Custom operations and trusted
/// server-side continuation APIs must enforce their own authorization boundaries.
/// </remarks>
public interface ITaskAuthorization
{
    /// <summary>Records ownership of a server-generated task before execution or push registration.</summary>
    /// <param name="taskId">The newly generated task identifier.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    ValueTask OnTaskCreatedAsync(string taskId, CancellationToken cancellationToken = default);

    /// <summary>Authorizes access before reading a task or performing task-scoped side effects.</summary>
    /// <param name="taskId">The requested task identifier.</param>
    /// <param name="operation">The requested operation.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <remarks>Throw <see cref="A2A.A2AException"/> with <see cref="A2A.A2AErrorCode.TaskNotFound"/> to conceal inaccessible tasks.</remarks>
    ValueTask AuthorizeAsync(string taskId, A2ATaskOperation operation, CancellationToken cancellationToken = default);

    /// <summary>Lists caller-visible tasks, applying authorization before pagination and counts.</summary>
    /// <param name="taskStore">The underlying task store, which is not automatically caller-scoped.</param>
    /// <param name="request">The requested filters and pagination.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Only authorized tasks, counts, and caller-bound continuation tokens.</returns>
    Task<ListTasksResponse> ListTasksAsync(ITaskStore taskStore, ListTasksRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Identifies an inbound operation on an existing task.</summary>
public enum A2ATaskOperation
{
    /// <summary>Read a task and its history.</summary>
    Get,
    /// <summary>Continue a task with another message, including streaming requests.</summary>
    Continue,
    /// <summary>Cancel a task.</summary>
    Cancel,
    /// <summary>Subscribe to a task's events.</summary>
    Subscribe,
    /// <summary>Create a task push configuration.</summary>
    CreatePushNotificationConfig,
    /// <summary>Read a task push configuration.</summary>
    GetPushNotificationConfig,
    /// <summary>List a task's push configurations.</summary>
    ListPushNotificationConfigs,
    /// <summary>Delete a task push configuration.</summary>
    DeletePushNotificationConfig,
}
