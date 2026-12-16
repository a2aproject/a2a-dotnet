namespace A2A;

/// <summary>
/// Configuration options for <see cref="A2AServer"/>.
/// </summary>
public sealed class A2AServerOptions
{
    /// <summary>
    /// Optional factory that captures a host-authenticated caller in a request-specific task policy.
    /// An unset factory preserves the existing host-managed authorization behavior.
    /// </summary>
    /// <remarks>
    /// Called once per inbound task operation, before task access. A configured factory must
    /// return a policy; returning null fails closed. Capture caller data here rather than accessing
    /// a live HTTP context during detached execution. The factory also applies without extension
    /// negotiation, in which case its argument is null. Custom operations and
    /// <c>A2A.A2AServer.ContinueTaskAsync</c> remain host-authorized entry points.
    /// </remarks>
    public Func<A2ARequestContext?, ITaskAuthorization?>? TaskAuthorizationFactory { get; set; }

    /// <summary>
    /// Whether the agent supports streaming message responses. Default: true.
    /// When false, <c>SendStreamingMessage</c> and <c>SubscribeToTask</c> fail with
    /// <see cref="A2AErrorCode.UnsupportedOperation"/>.
    /// </summary>
    /// <remarks>
    /// <c>AddA2AAgent</c> derives this value from the registered agent card,
    /// overriding any value set by its options configuration callback.
    /// </remarks>
    public bool SupportsStreaming { get; set; } = true;

    /// <summary>
    /// Media types accepted by the agent for incoming message parts.
    /// </summary>
    /// <remarks>
    /// <c>AddA2AAgent</c> derives this value from the registered agent card,
    /// overriding any value set by its options configuration callback.
    /// An empty collection disables media-type validation.
    /// </remarks>
    public IReadOnlyList<string> SupportedInputModes { get; set; } = [];

    /// <summary>
    /// Whether the agent advertises support for an extended agent card. Default: false.
    /// </summary>
    /// <remarks>
    /// <c>AddA2AAgent</c> derives this value from the registered agent card,
    /// overriding any value set by its options configuration callback.
    /// </remarks>
    public bool SupportsExtendedAgentCard { get; set; }

    /// <summary>
    /// Whether to automatically append the incoming user message to task history
    /// on continuation requests. Default: true.
    /// </summary>
    public bool AutoAppendHistory { get; set; } = true;
}
