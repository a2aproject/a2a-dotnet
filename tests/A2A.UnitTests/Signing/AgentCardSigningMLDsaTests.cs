using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2A.UnitTests.Signing;

/// <summary>
/// ML-DSA Agent Card signatures (RFC 9964), checked against mldsa_interop_vectors.json: one card signed by
/// @a2a-js/sdk with ES256 and ML-DSA-44. Tests that need ML-DSA return early where the platform lacks it
/// (MLDsa.IsSupported is false, for example on macOS or with OpenSSL older than 3.5).
/// </summary>
public class AgentCardSigningMLDsaTests
{
    private static readonly JsonDocument s_vectors = JsonCanonicalizerTests.Load("mldsa_interop_vectors.json");

    private static JsonElement Card => s_vectors.RootElement.GetProperty("card");

    private static JsonElement Jwk(string kid) =>
        s_vectors.RootElement.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("kid").GetString() == kid);

    private static bool MLDsaAvailable => AgentCardSigning.SupportedAlgorithms.Contains("ML-DSA-44");

    private static AgentCardKeyResolver Trusting(params AgentCardKey[] keys) =>
        (request, _) => ValueTask.FromResult<AgentCardKey?>(
            request.KeyId switch
            {
                "ec-1" => keys.FirstOrDefault(k => k.AsymmetricAlgorithm is not null),
                "mldsa-1" => keys.FirstOrDefault(k => k.AsymmetricAlgorithm is null),
                _ => null,
            });

    [Fact]
    public async Task DualSignedCard_VerifiesWithTheClassicalKeyAlone()
    {
        // Holds on every platform: a verifier without ML-DSA support uses the ES256 signature.
        using var ec = AgentCardSigning.ImportPublicJsonWebKey(Jwk("ec-1"));

        var result = await AgentCardSigning.VerifyAsync(Card, Trusting(ec));

        Assert.True(result.IsVerified);
        Assert.Equal("ec-1", result.KeyId);
    }

    [Fact]
    public void AkpKey_IsRejectedClearlyWhereMLDsaIsUnavailable()
    {
        if (MLDsaAvailable)
        {
            return;
        }

        Assert.DoesNotContain(AgentCardSigning.SupportedAlgorithms, a => a.StartsWith("ML-DSA", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => AgentCardSigning.ImportPublicJsonWebKey(Jwk("mldsa-1")));
    }

    [Theory]
    [InlineData("{\"kty\":\"AKP\",\"alg\":\"ML-DSA-44\"}")]
    [InlineData("{\"kty\":\"AKP\",\"pub\":\"AAAA\"}")]
    [InlineData("{\"kty\":\"AKP\",\"alg\":\"ML-DSA-99\",\"pub\":\"AAAA\"}")]
    [InlineData("{\"kty\":\"AKP\",\"alg\":\"ML-DSA-44\",\"pub\":\"AAAA\"}")]
    [InlineData("{\"kty\":\"AKP\",\"alg\":\"ML-DSA-44\",\"pub\":\"not base64url!\"}")]
    public void ImportPublicJsonWebKey_RejectsBadAkpKeys(string jwk)
    {
        using var document = JsonDocument.Parse(jwk);
        Assert.Throws<ArgumentException>(() => AgentCardSigning.ImportPublicJsonWebKey(document.RootElement));
    }

#if NET10_0_OR_GREATER
    [Fact]
    public async Task InteropCard_MLDsa44SignatureFromA2AJs_Verifies()
    {
        if (!MLDsaAvailable)
        {
            return;
        }

        using var pq = AgentCardSigning.ImportPublicJsonWebKey(Jwk("mldsa-1"));
        Assert.Equal("ML-DSA-44", pq.MLDsa!.Algorithm.Name);

        var result = await AgentCardSigning.VerifyAsync(Card, Trusting(pq), new AgentCardVerificationOptions { AllowedAlgorithms = ["ML-DSA-44"] });

        Assert.True(result.IsVerified);
        Assert.Equal("mldsa-1", result.KeyId);
        Assert.Equal("ML-DSA-44", result.Algorithm);
    }

    [Fact]
    public async Task RequiringMLDsa_RejectsACardWhoseMLDsaSignatureWasRemoved()
    {
        if (!MLDsaAvailable)
        {
            return;
        }

        using var ec = AgentCardSigning.ImportPublicJsonWebKey(Jwk("ec-1"));
        using var pq = AgentCardSigning.ImportPublicJsonWebKey(Jwk("mldsa-1"));
        using var strippedDocument = JsonDocument.Parse(StripSignature(Card.GetRawText(), "ML-DSA-44"));
        var stripped = strippedDocument.RootElement;
        var requirePostQuantum = new AgentCardVerificationOptions { AllowedAlgorithms = ["ML-DSA-44"] };

        Assert.True((await AgentCardSigning.VerifyAsync(stripped, Trusting(ec, pq))).IsVerified);
        Assert.False((await AgentCardSigning.VerifyAsync(stripped, Trusting(ec, pq), requirePostQuantum)).IsVerified);
    }

    [Theory]
    [InlineData("ML-DSA-44")]
    [InlineData("ML-DSA-65")]
    [InlineData("ML-DSA-87")]
    public async Task SignAndVerify_RoundTripsEachParameterSet(string algorithm)
    {
        if (!MLDsaAvailable)
        {
            return;
        }

        using var key = MLDsa.GenerateKey(ParameterSet(algorithm));
        using var publicKey = MLDsa.ImportMLDsaPublicKey(key.Algorithm, key.ExportMLDsaPublicKey());
        var card = AgentCardSigningTests.ProbeCard();

        // The algorithm defaults to the key's parameter set.
        var signature = AgentCardSigning.Sign(card, key, "pq");

        Assert.Contains($"\"alg\":\"{algorithm}\"", System.Text.Encoding.UTF8.GetString(Base64Url(signature.Protected!)));
        Assert.Equal(key.Algorithm.SignatureSizeInBytes, Base64Url(signature.Signature!).Length);
        Assert.True((await AgentCardSigning.VerifyAsync(card, (_, _) => ValueTask.FromResult<AgentCardKey?>(publicKey))).IsVerified);

        card.Description = "changed";
        Assert.False((await AgentCardSigning.VerifyAsync(card, (_, _) => ValueTask.FromResult<AgentCardKey?>(publicKey))).IsVerified);
    }

    [Fact]
    public async Task MismatchedKeysAndAlgorithms_AreRejected()
    {
        if (!MLDsaAvailable)
        {
            return;
        }

        using var mldsa44 = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);
        using var mldsa65 = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var card = AgentCardSigningTests.ProbeCard();

        Assert.Throws<ArgumentException>(() => AgentCardSigning.Sign(card, mldsa44, "pq", new AgentCardSigningOptions { Algorithm = "ML-DSA-65" }));
        Assert.Throws<ArgumentException>(() => AgentCardSigning.Sign(card, mldsa44, "pq", new AgentCardSigningOptions { Algorithm = "ES256" }));
        Assert.Throws<ArgumentException>(() => AgentCardSigning.Sign(card, ecdsa, "ec", new AgentCardSigningOptions { Algorithm = "ML-DSA-44" }));

        AgentCardSigning.Sign(card, mldsa44, "pq");
        var wrongSet = await AgentCardSigning.VerifyAsync(card, (_, _) => ValueTask.FromResult<AgentCardKey?>(mldsa65));
        var wrongType = await AgentCardSigning.VerifyAsync(card, (_, _) => ValueTask.FromResult<AgentCardKey?>(ecdsa));

        Assert.False(wrongSet.IsVerified);
        Assert.Contains("does not match the ML-DSA-65 key", wrongSet.Errors.Single());
        Assert.False(wrongType.IsVerified);
    }

    [Fact]
    public void ImportPublicJsonWebKey_AkpKeyFromA2AJs_MatchesTheEncodedPublicKey()
    {
        if (!MLDsaAvailable)
        {
            return;
        }

        var jwk = Jwk("mldsa-1");
        using var key = AgentCardSigning.ImportPublicJsonWebKey(jwk);

        Assert.Null(key.AsymmetricAlgorithm);
        Assert.Equal(Base64Url(jwk.GetProperty("pub").GetString()!), key.MLDsa!.ExportMLDsaPublicKey());
    }

    private static MLDsaAlgorithm ParameterSet(string algorithm) => algorithm switch
    {
        "ML-DSA-44" => MLDsaAlgorithm.MLDsa44,
        "ML-DSA-65" => MLDsaAlgorithm.MLDsa65,
        _ => MLDsaAlgorithm.MLDsa87,
    };

    private static string StripSignature(string cardJson, string algorithm)
    {
        var card = JsonNode.Parse(cardJson)!.AsObject();
        var signatures = card["signatures"]!.AsArray();
        foreach (var signature in signatures.ToList())
        {
            var header = System.Text.Encoding.UTF8.GetString(Base64Url(signature!["protected"]!.GetValue<string>()));
            if (header.Contains($"\"alg\":\"{algorithm}\"", StringComparison.Ordinal))
            {
                signatures.Remove(signature);
            }
        }

        return card.ToJsonString();
    }

    private static byte[] Base64Url(string text) =>
        AgentCardSigning.TryBase64UrlDecode(text, out var bytes) ? bytes : throw new FormatException(text);
#endif
}
