using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2A.UnitTests.Client;

public class A2ACardResolverVerificationTests
{
    [Fact]
    public async Task Discovery_VerifiesWithAnAsyncTrustedKeyResolver()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var card = SignedCard(key);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var policy = new AgentCardVerificationPolicy(async (request, token) =>
        {
            await Task.Yield();
            Assert.Equal(cancellation.Token, token);
            Assert.Equal("trusted-key", request.KeyId);
            calls++;
            return key;
        }, new() { AllowedAlgorithms = ["ES256"] });
        using var content = new TrackingContent(Serialize(card));
        using var http = CreateClient(content);

        var result = await new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = policy,
        }.GetAgentCardAsync(cancellation.Token);

        Assert.Equal(card.Name, result.Name);
        Assert.Single(result.Signatures!);
        Assert.Equal(1, calls);
        Assert.True(content.Disposed);
        // The resolver does not own either the HTTP client or the trusted key.
        var signedAgain = SignedCard(key);
        Assert.Single(signedAgain.Signatures!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_RejectsTamperingOnlyWhenVerificationIsEnabled(bool enabled)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var card = SignedCard(key);
        card.Name = "tampered";
        using var content = new TrackingContent(Serialize(card));
        using var http = CreateClient(content);
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = enabled ? Trust(key) : null,
        };

        if (enabled)
        {
            var error = await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());
            Assert.Equal("Agent Card signature verification failed.", error.Message);
        }
        else
        {
            Assert.Equal("tampered", (await resolver.GetAgentCardAsync()).Name);
        }
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData("unsigned")]
    [InlineData("malformed-signature")]
    [InlineData("unknown-key")]
    [InlineData("wrong-key")]
    [InlineData("disallowed-algorithm")]
    public async Task Discovery_RejectsCardsThatDoNotSatisfyThePolicy(string scenario)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var card = SignedCard(key);
        var policy = Trust(key);
        switch (scenario)
        {
            case "unsigned": card.Signatures = null; break;
            case "malformed-signature": card.Signatures![0].Signature = "invalid"; break;
            case "unknown-key": policy = new((_, _) => ValueTask.FromResult<AgentCardKey?>(null)); break;
            case "wrong-key": policy = Trust(wrongKey); break;
            case "disallowed-algorithm":
                policy = new((_, _) => throw new InvalidOperationException("Disallowed algorithms must not resolve keys."),
                    new() { AllowedAlgorithms = ["RS256"] });
                break;
        }
        using var content = new TrackingContent(Serialize(card));
        using var http = CreateClient(content);
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), 4096, http)
        {
            VerificationPolicy = policy,
        };

        await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData("{}", 0)]
    [InlineData("""{"protected":42,"signature":"invalid"}""", 1)]
    [InlineData("null", 0)]
    public async Task Discovery_OmitsMalformedEntriesWhenATrustedSignatureVerifies(string entry, int index)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signedCard = SignedCard(key);
        var json = JsonNode.Parse(Serialize(signedCard))!.AsObject();
        json["signatures"]!.AsArray().Insert(index, JsonNode.Parse(entry));
        using var http = CreateClient(new StringContent(json.ToJsonString()));
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http) { VerificationPolicy = Trust(key) };

        var card = await resolver.GetAgentCardAsync();

        Assert.Equal(signedCard.Name, card.Name);
        Assert.Equal(Assert.Single(signedCard.Signatures!).Signature, Assert.Single(card.Signatures!).Signature);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_VerifiesUnknownMembersBeforeModelDeserialization(bool tampered)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = JsonNode.Parse(Serialize(SignedCard(key)))!.AsObject();
        json["providerExtension"] = new JsonObject { ["routingPolicy"] = "original" };
        SignJson(json, key);
        if (tampered)
        {
            json["providerExtension"]!["routingPolicy"] = "tampered";
        }
        using var http = CreateClient(new StringContent(json.ToJsonString()));
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http) { VerificationPolicy = Trust(key) };

        if (tampered)
        {
            await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());
        }
        else
        {
            Assert.Equal("Signed agent", (await resolver.GetAgentCardAsync()).Name);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_VerifiesV03BeforeUpcastingAndDroppingSignatures(bool tampered)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = JsonNode.Parse("""
            {"protocolVersion":"0.3","name":"Legacy agent","description":"Signed legacy card",
             "version":"1.0","url":"https://agent.test/rpc","preferredTransport":"JSONRPC",
             "capabilities":{},"defaultInputModes":["text/plain"],"defaultOutputModes":["text/plain"],"skills":[]}
            """)!.AsObject();
        SignJson(json, key);
        if (tampered)
        {
            json["url"] = "https://other.test/rpc";
        }
        using var http = CreateClient(new StringContent(json.ToJsonString()));
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http) { VerificationPolicy = Trust(key) };

        if (tampered)
        {
            await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());
        }
        else
        {
            var card = await resolver.GetAgentCardAsync();
            Assert.Equal("https://agent.test/rpc", Assert.Single(card.SupportedInterfaces).Url);
            Assert.Null(card.Signatures);
        }
    }

    [Fact]
    public async Task Discovery_RejectsPythonV03SignatureUnderV1Canonicalization()
    {
        // Generated with a2a-sdk 0.3.26's create_agent_card_signer and verified by its create_signature_verifier.
        // This is the served model_dump(mode="json", exclude_none=True, by_alias=True) payload.
        const string json = """
            {"capabilities":{},"defaultInputModes":["text/plain"],"defaultOutputModes":["text/plain"],
             "description":"Signed by the Python v0.3 SDK","name":"Legacy Python agent",
             "preferredTransport":"JSONRPC","protocolVersion":"0.3.0","signatures":[{
               "protected":"eyJhbGciOiJFUzI1NiIsImtpZCI6InB5dGhvbi12MDMiLCJ0eXAiOiJKV1QifQ",
               "signature":"5-uiGwbSKCr-2kJ7fCBl-5jPafspC3fxFVqW8xunDM4ZaUjrLn9CJGyZ44r1nDG03j7X0H7fq_aU0jiDkJ3-kQ"
             }],"skills":[],"url":"https://agent.test/rpc","version":"1.0"}
            """;
        using var jwk = JsonDocument.Parse("""
            {"kty":"EC","crv":"P-256","x":"0sh9BPQp7iOemmvz6Tk5rtxxQceKX8QyVXKQ8A4Cquc",
             "y":"M0cyXYFiRHiKSIwY7Rj-lGun8AGadRtruqvIDwzFbmQ"}
            """);
        using var key = AgentCardSigning.ImportPublicJsonWebKey(jwk.RootElement);
        using var http = CreateClient(new StringContent(json));
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = new((request, _) =>
            {
                Assert.Equal("python-v03", request.KeyId);
                return ValueTask.FromResult<AgentCardKey?>(key);
            }),
        };

        var error = await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());

        Assert.Equal("Agent Card signature verification failed.", error.Message);
    }

    [Fact]
    public async Task Discovery_PropagatesCancellationDuringKeyResolutionAndDisposesResponse()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var content = new TrackingContent(Serialize(SignedCard(key)));
        using var http = CreateClient(content);
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = new(async (_, token) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return key;
            }),
        };

        var pending = resolver.GetAgentCardAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Discovery_DoesNotReturnACardIfKeyResolverIgnoresCancellation()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cancellation = new CancellationTokenSource();
        using var http = CreateClient(new StringContent(Serialize(SignedCard(key))));
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = new(async (_, _) =>
            {
                await cancellation.CancelAsync();
                return key;
            }),
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.GetAgentCardAsync(cancellation.Token));
    }

    [Fact]
    public async Task Discovery_DoesNotFallBackWhenKeyResolutionFails()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var content = new TrackingContent(Serialize(SignedCard(key)));
        using var http = CreateClient(content);
        var failure = new InvalidOperationException("Key service unavailable.");
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = new((_, _) => throw failure),
        };

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.GetAgentCardAsync()));
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("not-json")]
    public async Task Discovery_RejectsInvalidJsonWithoutResolvingKeys(string json)
    {
        using var http = CreateClient(new StringContent(json));
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), http)
        {
            VerificationPolicy = new((_, _) => throw new InvalidOperationException("Invalid cards must not resolve keys.")),
        };

        await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());
    }

    [Fact]
    public async Task Discovery_EnforcesTheResponseLimitBeforeKeyResolution()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var content = new TrackingContent(Serialize(SignedCard(key)));
        using var http = CreateClient(content);
        var resolver = new A2ACardResolver(new Uri("https://agent.test"), 32, http)
        {
            VerificationPolicy = new((_, _) => throw new InvalidOperationException("Oversized cards must not resolve keys.")),
        };

        var error = await Assert.ThrowsAsync<A2AException>(() => resolver.GetAgentCardAsync());
        Assert.IsType<HttpRequestException>(error.InnerException);
        Assert.True(content.Disposed);
    }

    private static AgentCard SignedCard(ECDsa key)
    {
        var card = new AgentCard
        {
            Name = "Signed agent",
            Description = "Discovery verification test",
            Version = "1.0",
            SupportedInterfaces = [new AgentInterface { Url = "https://agent.test/rpc", ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" }],
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            Skills = [],
        };
        AgentCardSigning.Sign(card, key, "trusted-key");
        return card;
    }

    private static AgentCardVerificationPolicy Trust(ECDsa key) =>
        new((request, _) => ValueTask.FromResult<AgentCardKey?>(request.KeyId == "trusted-key" ? key : null));

    private static string Serialize(AgentCard card) => JsonSerializer.Serialize(card, A2AJsonUtilities.DefaultOptions);

    // Test publisher for JSON members the SDK model cannot represent, including legacy fields.
    private static void SignJson(JsonObject card, ECDsa key)
    {
        card.Remove("signatures");
        using var document = JsonDocument.Parse(card.ToJsonString());
        var payload = JsonCanonicalizer.Canonicalize(document.RootElement, CanonicalSchema.AgentCard);
        var header = Encode(Encoding.UTF8.GetBytes("""{"alg":"ES256","kid":"trusted-key"}"""));
        var signature = key.SignData(Encoding.ASCII.GetBytes(header + "." + Encode(payload)),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        card["signatures"] = new JsonArray(new JsonObject { ["protected"] = header, ["signature"] = Encode(signature) });
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static HttpClient CreateClient(HttpContent content) =>
        new(new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));

    private sealed class TrackingContent(string json) : StringContent(json)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed |= disposing;
            base.Dispose(disposing);
        }
    }
}
