using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace A2A;

/// <summary>
/// A key that signs or verifies Agent Card signatures: an <see cref="ECDsa"/> or <see cref="RSA"/> key.
/// </summary>
/// <remarks>
/// <para>
/// Keys convert implicitly, so an <see cref="ECDsa"/> or <see cref="RSA"/> instance can be passed wherever an
/// <see cref="AgentCardKey"/> is expected, and a <see langword="null"/> key converts to <see langword="null"/>.
/// </para>
/// <para>
/// The wrapper exists so that key types which do not derive from <see cref="System.Security.Cryptography.AsymmetricAlgorithm"/>
/// can be used without changing <see cref="AgentCardSigning.Sign"/> or <see cref="AgentCardKeyResolver"/>.
/// Disposing an <see cref="AgentCardKey"/> disposes the key it wraps.
/// </para>
/// </remarks>
public sealed class AgentCardKey : IDisposable
{
    /// <summary>Wraps an ECDSA or RSA key.</summary>
    /// <param name="key">The key. Other <see cref="System.Security.Cryptography.AsymmetricAlgorithm"/> types are rejected when the key is used.</param>
    public AgentCardKey(AsymmetricAlgorithm key)
    {
        ArgumentNullException.ThrowIfNull(key);
        AsymmetricAlgorithm = key;
    }

    /// <summary>Gets the wrapped ECDSA or RSA key.</summary>
    public AsymmetricAlgorithm? AsymmetricAlgorithm { get; }

    /// <summary>Wraps an ECDSA or RSA key.</summary>
    /// <param name="key">The key, or <see langword="null"/>.</param>
    /// <returns>The wrapped key, or <see langword="null"/> when <paramref name="key"/> is <see langword="null"/>.</returns>
    [return: NotNullIfNotNull(nameof(key))]
    public static implicit operator AgentCardKey?(AsymmetricAlgorithm? key) => key is null ? null : new(key);

    /// <summary>Wraps an ECDSA or RSA key.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The wrapped key.</returns>
    public static AgentCardKey FromAsymmetricAlgorithm(AsymmetricAlgorithm key) => new(key);

    /// <summary>Disposes the wrapped key.</summary>
    public void Dispose() => AsymmetricAlgorithm?.Dispose();

    /// <summary>Gets the name of the wrapped key's type, for error messages.</summary>
    internal string TypeName => AsymmetricAlgorithm?.GetType().Name ?? "unknown";
}
