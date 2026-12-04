using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace A2A;

/// <summary>
/// A key that signs or verifies Agent Card signatures: an <see cref="ECDsa"/> or <see cref="RSA"/> key, or on
/// .NET 10 or later an ML-DSA key (<c>MLDsa</c>).
/// </summary>
/// <remarks>
/// <para>
/// Keys convert implicitly, so an <see cref="ECDsa"/>, <see cref="RSA"/> or (on .NET 10 or later) <c>MLDsa</c> instance can be passed wherever an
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

    /// <summary>Gets the wrapped ECDSA or RSA key, or <see langword="null"/> when the key is of another type.</summary>
    public AsymmetricAlgorithm? AsymmetricAlgorithm { get; }

#if NET10_0_OR_GREATER
    /// <summary>Wraps an ML-DSA key (FIPS 204), used with the <c>ML-DSA-44</c>, <c>ML-DSA-65</c> and <c>ML-DSA-87</c> algorithms of RFC 9964.</summary>
    /// <param name="key">The key.</param>
    public AgentCardKey(MLDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        MLDsa = key;
    }

    /// <summary>Gets the wrapped ML-DSA key, or <see langword="null"/> when the key is of another type.</summary>
    public MLDsa? MLDsa { get; }

    /// <summary>Wraps an ML-DSA key.</summary>
    /// <param name="key">The key, or <see langword="null"/>.</param>
    /// <returns>The wrapped key, or <see langword="null"/> when <paramref name="key"/> is <see langword="null"/>.</returns>
    [return: NotNullIfNotNull(nameof(key))]
    public static implicit operator AgentCardKey?(MLDsa? key) => key is null ? null : new(key);

    /// <summary>Wraps an ML-DSA key.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The wrapped key.</returns>
    public static AgentCardKey FromMLDsa(MLDsa key) => new(key);
#endif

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
    public void Dispose()
    {
        AsymmetricAlgorithm?.Dispose();
#if NET10_0_OR_GREATER
        MLDsa?.Dispose();
#endif
    }

    /// <summary>Gets the name of the wrapped key's type, for error messages.</summary>
#if NET10_0_OR_GREATER
    internal string TypeName => AsymmetricAlgorithm?.GetType().Name ?? MLDsa?.GetType().Name ?? "unknown";
#else
    internal string TypeName => AsymmetricAlgorithm?.GetType().Name ?? "unknown";
#endif
}
