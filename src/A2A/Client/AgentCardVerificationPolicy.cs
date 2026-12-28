namespace A2A;

/// <summary>
/// Requires an Agent Card discovered by <see cref="A2ACardResolver"/> to have a valid signature
/// under an application-trusted key.
/// </summary>
public sealed class AgentCardVerificationPolicy
{
    /// <summary>Initializes a verification policy with an application-owned trusted-key resolver.</summary>
    /// <param name="keyResolver">Resolves a signature to a trusted key, or returns <see langword="null"/> to reject it.
    /// The application retains ownership of returned keys. Card-provided key URLs are not fetched by the SDK.</param>
    /// <param name="options">Optional restrictions on accepted signature algorithms.</param>
    public AgentCardVerificationPolicy(AgentCardKeyResolver keyResolver, AgentCardVerificationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(keyResolver);
        KeyResolver = keyResolver;
        Options = options;
    }

    /// <summary>Gets the application-owned trusted-key resolver.</summary>
    public AgentCardKeyResolver KeyResolver { get; }

    /// <summary>Gets the verification options, or <see langword="null"/> to accept all supported algorithms.</summary>
    public AgentCardVerificationOptions? Options { get; }
}
