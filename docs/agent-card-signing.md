# Agent Card Signing

An Agent Card can carry JSON Web Signatures so that a client can check who published it and that nobody changed it on the way. The A2A specification defines this in [Section 8.4](https://a2a-protocol.org/latest/specification/#84-agent-card-signing). `AgentCardSigning` implements it.

## What is signed

A signature covers the card's canonical form: the card without its `signatures` member, with Protocol Buffers field presence applied, serialized with the JSON Canonicalization Scheme ([RFC 8785](https://www.rfc-editor.org/rfc/rfc8785)). Field presence follows Section 8.4.1:

- `REQUIRED` fields are always included, even when empty.
- Fields with the `optional` keyword are included whenever they are set, even to a default value. For example, `capabilities.streaming: false` is signed.
- Other fields are left out when they hold their default value: an empty string, `false`, zero, an empty list or an empty map. For example, an extension's `required: false` is not signed.
- The contents of `google.protobuf.Struct` fields, such as an extension's `params`, are data and are signed as they are.
- A JSON `null` on a field the card defines means the field is not set, as in ProtoJSON.
- Members the card does not define are always signed, whatever their value, so nothing can be added to a signed card without breaking its signature.
- Two members of one object whose names differ only by case are rejected, because the SDK reads Agent Card JSON case-insensitively. Map keys, such as security scheme names, are exempt.

The signature is a detached JWS: `protected` holds the base64url protected header and `signature` the signature value. The SDK signs and verifies ES256, ES384, ES512, RS256, RS384, RS512, PS256, PS384 and PS512. RSA keys must have at least 2048 bits. On .NET 10 or later it also signs and verifies ML-DSA-44, ML-DSA-65 and ML-DSA-87 where the platform supports ML-DSA; see [Post-quantum signatures](#post-quantum-signatures-ml-dsa).

The canonical bytes match the ones a2a-python, @a2a-js/sdk and a2a-go produce for the shared interop vectors in `tests/A2A.UnitTests/Signing/Vectors`.

## Sign a card

```csharp
using System.Security.Cryptography;
using A2A;

using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

var card = new AgentCard { /* ... */ };
AgentCardSigning.Sign(card, key, keyId: "agent-key-2026", new AgentCardSigningOptions
{
    Algorithm = "ES256",
    JwksUrl = new Uri("https://agent.example.com/.well-known/jwks.json"),
});
```

`Sign` adds the signature to `card.Signatures` and returns it. Sign the card after every other change: any later edit to a signed field invalidates the signature. To rotate keys, add a signature with the new key next to the old one.

## Verify a card

Verification succeeds when at least one signature is valid under a key your resolver returns.

```csharp
AgentCardKeyResolver resolver = (request, cancellationToken) =>
    ValueTask.FromResult<AgentCardKey?>(trustedKeys.Find(provider, request.KeyId));

var result = await AgentCardSigning.VerifyAsync(card, resolver, new AgentCardVerificationOptions
{
    AllowedAlgorithms = ["ES256"],
});

if (!result.IsVerified)
{
    // result.Errors says why each signature was rejected.
}
```

To verify a card exactly as it was served, pass the JSON instead of the model. Members the SDK model does not define, for example fields from a newer protocol version, are then covered too:

```csharp
using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
var result = await AgentCardSigning.VerifyAsync(document.RootElement, resolver);
```

Keys are passed as `AgentCardKey`. `ECDsa` and `RSA` instances convert to it implicitly, so `Sign` and the resolver accept them directly, and a resolver can return `null` for a key it does not trust. `AgentCardSigning.ImportPublicJsonWebKey` turns an `EC` or `RSA` JSON Web Key into an `AgentCardKey`; disposing that key disposes the imported `ECDsa` or `RSA` instance. The SDK does not dispose keys a resolver returns, so keep them in a cache you own rather than creating one per call.

When a card object or its signatures are malformed, verification does not throw: it returns a result with `IsVerified` set to `false` and the reasons in `Errors`. Each signature entry is read on its own, so a malformed entry is reported at its index and the entries after it are still checked. An unprotected `header` must not repeat a protected header parameter or set `crit` or `b64` (RFC 7515 Section 7.2.1, RFC 7797 Section 3); such a signature fails, and `Sign` rejects such a `Header` option. Errors quote header values with control characters removed, but they still contain text from the card, so treat them as untrusted when you log them.

## Verify during discovery

`A2ACardResolver` does not verify signatures by default. Set `VerificationPolicy`
to require a signature under an application-trusted key before discovery returns
a card:

```csharp
AgentCardKeyResolver trustedKeys = (request, cancellationToken) =>
    ValueTask.FromResult<AgentCardKey?>(trustedKeysForThisProvider.Find(request.KeyId));

var discovery = new A2ACardResolver(new Uri("https://agent.example.com"), httpClient)
{
    VerificationPolicy = new AgentCardVerificationPolicy(trustedKeys,
        new AgentCardVerificationOptions { AllowedAlgorithms = ["ES256"] }),
};

var card = await discovery.GetAgentCardAsync(cancellationToken);
```

As in the manual verification example, the application supplies the trusted-key
store (`trustedKeysForThisProvider`) and owns the keys it returns. The resolver
does not fetch key URLs advertised by the card.

The policy uses the received JSON, including members the SDK model does not
define, before deserialization or v0.3 conversion. It uses the same canonicalization
rules and algorithm support as `AgentCardSigning.VerifyAsync`. For a v0.3 card,
the A2A 1.0 rules still apply to the original payload. Signatures made by the
Python SDK 0.3.26 can fail verification even with a trusted key. That SDK can
omit fields such as `preferredTransport` and `protocolVersion` when signing,
then include them when serving the card. The returned v1 representation omits
the original signatures because they do not sign the converted card.

Discovery throws an `A2AException` if no signature satisfies the policy.
After verification, the resolver omits null and malformed
signature entries that cannot be deserialized.
Cancellation and trusted-key resolver failures abort discovery; they never fall
back to accepting an unverified card. The existing response size limit applies
before verification. Leaving `VerificationPolicy` unset preserves discovery's
existing behavior, including accepting unsigned cards.

## Choosing keys

The `kid` and `jku` in a signature come from the card, so whoever served the card chose them. The resolver decides which keys are trusted:

- Map the `kid` to a key you already trust for that agent's provider, for example one pinned in configuration or published by a registry you trust.
- The SDK never fetches `jku`. Fetch it only if you have decided to trust that URL for that provider, and only over HTTPS.
- Do not return expired or revoked keys (Section 8.4.3).
- Restrict `AllowedAlgorithms` to the algorithms your providers use.

When a JWK Set is consumed by other SDKs, include each key's `alg`. Some JOSE libraries assume RS256 for an RSA key that has no `alg`, and then reject PS256 signatures made with it.

## Post-quantum signatures (ML-DSA)

On .NET 10 or later the SDK supports the ML-DSA algorithms that [RFC 9964](https://www.rfc-editor.org/rfc/rfc9964) registers for JOSE: `ML-DSA-44`, `ML-DSA-65` and `ML-DSA-87`, as pure ML-DSA with an empty context. They are available where `MLDsa.IsSupported` is `true`: Windows with ML-DSA support in CNG, and Linux with OpenSSL 3.5 or later. `AgentCardSigning.SupportedAlgorithms` lists them only on those platforms.

An Agent Card can carry an ML-DSA signature next to a classical one, so that clients without ML-DSA keep verifying the classical signature:

```csharp
using var classicalKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var postQuantumKey = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44);

AgentCardSigning.Sign(card, classicalKey, keyId: "agent-key-2026");
AgentCardSigning.Sign(card, postQuantumKey, keyId: "agent-pq-key-2026"); // alg ML-DSA-44, from the key
```

Publish the ML-DSA public key as an `AKP` JSON Web Key (RFC 9964 Section 4) with its `alg`; `AgentCardSigning.ImportPublicJsonWebKey` reads it.

Verification succeeds when any one signature verifies, and removing a signature from `signatures` does not invalidate the others. A client that wants post-quantum protection must therefore require it with `AllowedAlgorithms`:

```csharp
var result = await AgentCardSigning.VerifyAsync(card, resolver, new AgentCardVerificationOptions
{
    AllowedAlgorithms = ["ML-DSA-44", "ML-DSA-65", "ML-DSA-87"],
});
```
