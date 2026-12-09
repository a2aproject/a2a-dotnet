using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace A2A.AspNetCore;

/// <summary>
/// Static processor class for handling A2A HTTP requests in ASP.NET Core applications.
/// </summary>
internal static class A2AHttpProcessor
{
    internal static Task<IResult> GetTaskAsync(IA2ARequestHandler requestHandler, ILogger logger, string id, int? historyLength, string? metadata, CancellationToken cancellationToken)
        => WithExceptionHandlingAsync(logger, "GetTask", async ct =>
        {
            var agentTask = await requestHandler.GetTaskAsync(new GetTaskRequest
            {
                Id = id,
                HistoryLength = historyLength,
            }, null, ct).ConfigureAwait(false);

            return new JsonRpcResponseResult(JsonRpcResponse.CreateJsonRpcResponse(new JsonRpcId("http"), agentTask));
        }, id, cancellationToken: cancellationToken);

    internal static Task<IResult> CancelTaskAsync(IA2ARequestHandler requestHandler, ILogger logger, string id, CancellationToken cancellationToken)
        => WithExceptionHandlingAsync(logger, "CancelTask", async ct =>
        {
            var cancelledTask = await requestHandler.CancelTaskAsync(new CancelTaskRequest { Id = id }, null, ct).ConfigureAwait(false);
            return new JsonRpcResponseResult(JsonRpcResponse.CreateJsonRpcResponse(new JsonRpcId("http"), cancelledTask));
        }, id, cancellationToken: cancellationToken);

    internal static Task<IResult> SendMessageAsync(IA2ARequestHandler requestHandler, ILogger logger, SendMessageRequest sendRequest, CancellationToken cancellationToken)
        => WithExceptionHandlingAsync(logger, "SendMessage", async ct =>
        {
            A2AHttpRequestPolicy.NormalizeIncomingRequest(sendRequest, "HTTP+JSON", "SendMessage");
            var result = await requestHandler.SendMessageAsync(sendRequest, null, ct).ConfigureAwait(false);
            return new JsonRpcResponseResult(JsonRpcResponse.CreateJsonRpcResponse(new JsonRpcId("http"), result));
        }, cancellationToken: cancellationToken);

    internal static IResult SendMessageStream(IA2ARequestHandler requestHandler, ILogger logger, SendMessageRequest sendRequest, CancellationToken cancellationToken)
        => WithExceptionHandling(logger, nameof(SendMessageStream), () =>
        {
            A2AHttpRequestPolicy.NormalizeIncomingRequest(sendRequest, "HTTP+JSON", "SendStreamingMessage");
            var events = requestHandler.SendStreamingMessageAsync(sendRequest, null, cancellationToken);
            return new JsonRpcStreamedResult(events, new JsonRpcId("http"));
        });

    internal static IResult SubscribeToTask(IA2ARequestHandler requestHandler, ILogger logger, string id, CancellationToken cancellationToken)
        => WithExceptionHandling(logger, nameof(SubscribeToTask), () =>
        {
            var events = requestHandler.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = id }, null, cancellationToken);
            return new JsonRpcStreamedResult(events, new JsonRpcId("http"));
        }, id);

    private static async Task<IResult> WithExceptionHandlingAsync(ILogger logger, string activityName,
        Func<CancellationToken, Task<IResult>> operation, string? taskId = null, CancellationToken cancellationToken = default)
    {
        using var activity = A2AAspNetCoreDiagnostics.Source.StartActivity(activityName, ActivityKind.Server);
        if (taskId is not null)
        {
            activity?.SetTag("task.id", taskId);
        }

        try
        {
            return await operation(cancellationToken);
        }
        catch (A2AException ex)
        {
            logger.A2AErrorInActivityName(ex, activityName);
            return MapA2AExceptionToHttpResult(ex);
        }
        catch (Exception ex)
        {
            logger.UnexpectedErrorInActivityName(ex, activityName);
            return new A2AErrorResult(new A2AException("An internal error occurred.", A2AErrorCode.InternalError));
        }
    }

    private static IResult WithExceptionHandling(ILogger logger, string activityName,
        Func<IResult> operation, string? taskId = null)
    {
        using var activity = A2AAspNetCoreDiagnostics.Source.StartActivity(activityName, ActivityKind.Server);
        if (taskId is not null)
        {
            activity?.SetTag("task.id", taskId);
        }

        try
        {
            return operation();
        }
        catch (A2AException ex)
        {
            logger.A2AErrorInActivityName(ex, activityName);
            return MapA2AExceptionToHttpResult(ex);
        }
        catch (Exception ex)
        {
            logger.UnexpectedErrorInActivityName(ex, activityName);
            return new A2AErrorResult(new A2AException("An internal error occurred.", A2AErrorCode.InternalError));
        }
    }

    private static A2AErrorResult MapA2AExceptionToHttpResult(A2AException exception) =>
        new A2AErrorResult(exception);

    // ======= REST API handler methods =======

    // REST handler: Get task by ID
    internal static Task<IResult> GetTaskRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string id, int? historyLength, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.GetTask", async ct =>
        {
            var result = await requestHandler.GetTaskAsync(
                new GetTaskRequest { Id = id, HistoryLength = historyLength }, requestContext, ct).ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, id, cancellationToken);

    // REST handler: Cancel task
    internal static Task<IResult> CancelTaskRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string id, HttpRequest httpRequest, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.CancelTask", async ct =>
        {
            // REST supplies the required Id through the route, not the JSON body.
            var request = new CancelTaskRequest { Id = id };
            using var body = new MemoryStream();
            await httpRequest.Body.CopyToAsync(body, ct).ConfigureAwait(false);
            if (body.Length > 0)
            {
                try
                {
                    body.Position = 0;
                    using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        throw new JsonException("The cancellation request body must be a JSON object.");
                    }

                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        var propertyName = property.Name;
                        if (propertyName.Equals("metadata", StringComparison.OrdinalIgnoreCase))
                        {
                            request.Metadata = (Dictionary<string, JsonElement>?)property.Value.Deserialize(
                                A2AJsonUtilities.DefaultOptions.GetTypeInfo(typeof(Dictionary<string, JsonElement>)));
                        }
                        else if (propertyName.Equals("tenant", StringComparison.OrdinalIgnoreCase))
                        {
                            request.Tenant = (string?)property.Value.Deserialize(
                                A2AJsonUtilities.DefaultOptions.GetTypeInfo(typeof(string)));
                        }
                    }
                }
                catch (JsonException ex)
                {
                    throw new A2AException("The cancellation request body is invalid.", ex, A2AErrorCode.InvalidParams);
                }
            }

            A2AHttpRequestPolicy.NormalizeIncomingRequest(request, "HTTP+JSON", "CancelTask");
            var result = await requestHandler.CancelTaskAsync(
                request, requestContext, ct).ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, id, cancellationToken);

    // REST handler: Send message
    internal static Task<IResult> SendMessageRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, SendMessageRequest request, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.SendMessage", async ct =>
        {
            A2AHttpRequestPolicy.NormalizeIncomingRequest(request, "HTTP+JSON", "SendMessage");
            ValidateSendMessageRequest(request);
            var result = await requestHandler.SendMessageAsync(request, requestContext, ct).ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, cancellationToken: cancellationToken);

    // REST handler: Send streaming message
    internal static IResult SendMessageStreamRest(
        IA2ARequestHandler requestHandler, ILogger logger, SendMessageRequest request, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandling(logger, "REST.SendMessageStream", () =>
        {
            A2AHttpRequestPolicy.NormalizeIncomingRequest(request, "HTTP+JSON", "SendStreamingMessage");
            ValidateSendMessageRequest(request);
            var events = requestHandler.SendStreamingMessageAsync(request, requestContext, cancellationToken);
            return new A2AEventStreamResult(events);
        });

    /// <summary>
    /// Validates a REST-bound <see cref="SendMessageRequest"/>, mirroring the JSON-RPC
    /// binding validation in <see cref="A2AJsonRpcProcessor"/>. The REST endpoints
    /// use <c>[FromBody]</c> model binding, which does not enforce a non-empty message parts
    /// list on its own.
    /// </summary>
    /// <param name="request">The send message request to validate.</param>
    /// <exception cref="A2AException">Thrown with <see cref="A2AErrorCode.InvalidParams"/> when the message parts list is empty.</exception>
    private static void ValidateSendMessageRequest(SendMessageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Message is not { Parts.Count: > 0 })
        {
            throw new A2AException("Message parts cannot be empty", A2AErrorCode.InvalidParams);
        }
    }

    // REST handler: Subscribe to task
    internal static IResult SubscribeToTaskRest(
        IA2ARequestHandler requestHandler, ILogger logger, string id, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandling(logger, "REST.SubscribeToTask", () =>
        {
            var events = requestHandler.SubscribeToTaskAsync(
                new SubscribeToTaskRequest { Id = id }, requestContext, cancellationToken);
            return new A2AEventStreamResult(events);
        }, id);

    // REST handler: List tasks
    internal static Task<IResult> ListTasksRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string? contextId, string? status, int? pageSize,
        string? pageToken, int? historyLength, DateTimeOffset? statusTimestampAfter,
        bool? includeArtifacts, CancellationToken cancellationToken, A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.ListTasks", async ct =>
        {
            var request = new ListTasksRequest
            {
                ContextId = contextId,
                PageSize = pageSize,
                PageToken = pageToken,
                HistoryLength = historyLength,
            };
            if (!string.IsNullOrEmpty(status))
            {
                if (!TryParseTaskState(status, out var taskState))
                {
                    return new A2AErrorResult(new A2AException(
                        $"Invalid status filter: '{status}'.",
                        A2AErrorCode.InvalidParams));
                }
                request.Status = taskState;
            }
            request.StatusTimestampAfter = statusTimestampAfter;
            request.IncludeArtifacts = includeArtifacts;

            var result = await requestHandler.ListTasksAsync(request, requestContext, ct).ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, cancellationToken: cancellationToken);

    private static readonly Dictionary<string, TaskState> s_taskStateWireNames =
        new Dictionary<string, TaskState>(StringComparer.OrdinalIgnoreCase)
        {
            ["TASK_STATE_UNSPECIFIED"] = TaskState.Unspecified,
            ["TASK_STATE_SUBMITTED"] = TaskState.Submitted,
            ["TASK_STATE_WORKING"] = TaskState.Working,
            ["TASK_STATE_COMPLETED"] = TaskState.Completed,
            ["TASK_STATE_FAILED"] = TaskState.Failed,
            ["TASK_STATE_CANCELED"] = TaskState.Canceled,
            ["TASK_STATE_INPUT_REQUIRED"] = TaskState.InputRequired,
            ["TASK_STATE_REJECTED"] = TaskState.Rejected,
            ["TASK_STATE_AUTH_REQUIRED"] = TaskState.AuthRequired,
        };

    private static bool TryParseTaskState(string value, out TaskState state)
    {
        return s_taskStateWireNames.TryGetValue(value, out state);
    }

    // REST handler: Get extended agent card
    internal static Task<IResult> GetExtendedAgentCardRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, CancellationToken cancellationToken,
        A2ACustomOperationRegistry? registry = null, A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.GetExtendedAgentCard", async ct =>
        {
            var result = await requestHandler.GetExtendedAgentCardAsync(
                new GetExtendedAgentCardRequest(), requestContext, ct).ConfigureAwait(false);
            if (registry is not null) result = registry.PrepareAgentCard(result);
            return new A2AResponseResult(result);
        }, cancellationToken: cancellationToken);

    // REST handler: Create push notification config
    internal static Task<IResult> CreatePushNotificationConfigRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string taskId, TaskPushNotificationConfig config, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.CreatePushNotificationConfig", async ct =>
        {
            // Route provides the authoritative taskId; override whatever the body sent
            config.TaskId = taskId;
            A2AHttpRequestPolicy.NormalizeIncomingRequest(
                config, "HTTP+JSON", "CreateTaskPushNotificationConfig");
            var result = await requestHandler.CreateTaskPushNotificationConfigAsync(config, requestContext, ct).ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, taskId, cancellationToken);

    // REST handler: List push notification configs for a task
    internal static Task<IResult> ListPushNotificationConfigRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string taskId, int? pageSize, string? pageToken,
        CancellationToken cancellationToken, A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.ListPushNotificationConfig", async ct =>
        {
            var request = new ListTaskPushNotificationConfigsRequest
            {
                TaskId = taskId,
                PageSize = pageSize,
                PageToken = pageToken,
            };
            var result = await requestHandler.ListTaskPushNotificationConfigsAsync(request, requestContext, ct)
                .ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, taskId, cancellationToken);

    // REST handler: Get push notification config
    internal static Task<IResult> GetPushNotificationConfigRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string taskId, string configId, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.GetPushNotificationConfig", async ct =>
        {
            var request = new GetTaskPushNotificationConfigRequest { TaskId = taskId, Id = configId };
            var result = await requestHandler.GetTaskPushNotificationConfigAsync(request, requestContext, ct).ConfigureAwait(false);
            return new A2AResponseResult(result);
        }, taskId, cancellationToken);

    // REST handler: Delete push notification config.
    // The method returns google.protobuf.Empty, so a successful delete responds with an empty JSON object.
    internal static Task<IResult> DeletePushNotificationConfigRestAsync(
        IA2ARequestHandler requestHandler, ILogger logger, string taskId, string configId, CancellationToken cancellationToken,
        A2ARequestContext? requestContext = null)
        => WithExceptionHandlingAsync(logger, "REST.DeletePushNotificationConfig", async ct =>
        {
            var request = new DeleteTaskPushNotificationConfigRequest { TaskId = taskId, Id = configId };
            await requestHandler.DeleteTaskPushNotificationConfigAsync(request, requestContext, ct).ConfigureAwait(false);
            return Results.Text("{}", "application/a2a+json");
        }, taskId, cancellationToken);
}

/// <summary>IResult for REST API JSON responses.</summary>
internal sealed class A2AResponseResult : IResult
{
    private readonly object _response;
    private readonly Type _responseType;

    internal A2AResponseResult(SendMessageResponse response) { _response = response; _responseType = typeof(SendMessageResponse); }
    internal A2AResponseResult(AgentTask task) { _response = task; _responseType = typeof(AgentTask); }
    internal A2AResponseResult(ListTasksResponse response) { _response = response; _responseType = typeof(ListTasksResponse); }
    internal A2AResponseResult(AgentCard card) { _response = card; _responseType = typeof(AgentCard); }
    internal A2AResponseResult(TaskPushNotificationConfig config) { _response = config; _responseType = typeof(TaskPushNotificationConfig); }
    internal A2AResponseResult(ListTaskPushNotificationConfigsResponse response) { _response = response; _responseType = typeof(ListTaskPushNotificationConfigsResponse); }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.ContentType = "application/a2a+json";
        await JsonSerializer.SerializeAsync(httpContext.Response.Body, _response,
            A2AJsonUtilities.DefaultOptions.GetTypeInfo(_responseType));
    }
}

/// <summary>IResult for REST API Server-Sent Events streaming.</summary>
internal sealed class A2AEventStreamResult : IResult
{
    private readonly IAsyncEnumerable<StreamResponse> _events;

    internal A2AEventStreamResult(IAsyncEnumerable<StreamResponse> events) => _events = events;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        IAsyncEnumerator<StreamResponse> enumerator;
        try
        {
            enumerator = _events.GetAsyncEnumerator(httpContext.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(httpContext, ex, streamStarted: false).ConfigureAwait(false);
            return;
        }

        Exception? failure = null;
        var streamStarted = false;
        var completedWithoutEvents = false;
        try
        {
            if (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                ConfigureSseResponse(httpContext);
                streamStarted = true;

                do
                {
#pragma warning disable VSTHRD103 // Serialize to string is not blocking I/O
                    var json = JsonSerializer.Serialize(enumerator.Current,
                        A2AJsonUtilities.DefaultOptions.GetTypeInfo(typeof(StreamResponse)));
#pragma warning restore VSTHRD103
                    await httpContext.Response.BodyWriter.WriteAsync(
                        Encoding.UTF8.GetBytes($"data: {json}\n\n"), httpContext.RequestAborted);
                    await httpContext.Response.BodyWriter.FlushAsync(httpContext.RequestAborted);
                }
                while (await enumerator.MoveNextAsync().ConfigureAwait(false));
            }
            else
            {
                completedWithoutEvents = true;
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected — expected
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            try
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Client disconnected — expected
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            await WriteErrorAsync(httpContext, failure, streamStarted).ConfigureAwait(false);
        }
        else if (completedWithoutEvents)
        {
            ConfigureSseResponse(httpContext);
        }
    }

    private static void ConfigureSseResponse(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = "text/event-stream";
        httpContext.Response.Headers.CacheControl = "no-cache,no-store";
        httpContext.Response.Headers.Pragma = "no-cache";
        httpContext.Response.Headers.ContentEncoding = "identity";

        var bufferingFeature = httpContext.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        bufferingFeature.DisableBuffering();
    }

    private static async Task WriteErrorAsync(HttpContext httpContext, Exception exception, bool streamStarted)
    {
        if (!streamStarted)
        {
            var error = exception is A2AException a2aException
                ? a2aException
                : new A2AException("An internal error occurred.", A2AErrorCode.InternalError);
            await new A2AErrorResult(error).ExecuteAsync(httpContext).ConfigureAwait(false);
            return;
        }

        try
        {
            var errorJson = BuildErrorJson(exception);
            await httpContext.Response.BodyWriter.WriteAsync(
                Encoding.UTF8.GetBytes($"data: {errorJson}\n\n"),
                httpContext.RequestAborted);
            await httpContext.Response.BodyWriter.FlushAsync(httpContext.RequestAborted);
        }
        catch
        {
            // Response body no longer writable
        }
    }

    /// <summary>
    /// Builds a structured SSE error event payload: <c>{"error":{"code":..,"message":..,"data":..}}</c>.
    /// Mirrors the JSON-RPC error object (<see cref="JsonRpcError"/>) so REST and JSON-RPC
    /// transports return consistent errors.
    /// </summary>
    /// <param name="exception">The exception to render as an SSE error event.</param>
    /// <returns>The JSON payload for the SSE error event.</returns>
    private static string BuildErrorJson(Exception exception)
    {
        var errorCode = exception is A2AException a2aException
            ? a2aException.ErrorCode
            : A2AErrorCode.InternalError;
        var message = exception is A2AException a2aEx
            ? a2aEx.Message
            : "An internal error occurred during streaming.";

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteNumber("code", (int)errorCode);
            writer.WriteString("message", message);

            if (A2AErrorCodeMapping.IsA2ASpecificError(errorCode))
            {
                var reason = A2AErrorCodeMapping.GetReasonString(errorCode);
                if (reason is not null)
                {
                    writer.WritePropertyName("data");
                    writer.WriteStartArray();
                    writer.WriteStartObject();
                    writer.WriteString("@type", "type.googleapis.com/google.rpc.ErrorInfo");
                    writer.WriteString("reason", reason);
                    writer.WriteString("domain", "a2a-protocol.org");
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
