# Security Guide

This document describes the security model for the A2A .NET SDK, including what the SDK enforces, what is delegated to the application, and developer guidance for each trust boundary.

> **Summary for application developers:** The SDK handles protocol mechanics (serialization, JSON-RPC dispatch, task lifecycle). Authentication, authorization, HTTPS, rate limiting, webhook safety, tenant isolation, and production storage are **your responsibility** as the application author.

---

## Security Assumptions

The following assumptions define the responsibility boundary between the SDK and the application. These are not optional considerations — each one describes a class of vulnerabilities that will arise if the assumption is violated.

### 1. Authentication and Authorization (ASP.NET Core)

The A2A protocol expects authentication at the HTTP layer, not in the JSON-RPC payload. The SDK does **not** apply any authentication or authorization to A2A endpoints.

**Required application controls:**
- Apply authentication middleware (JWT bearer, API key, mTLS, etc.) to all A2A endpoints, including `/.well-known/agent-card.json` for protected agents.
- Enforce authorization per endpoint, per method, and per tenant.
- Use HTTPS/TLS in production; set HSTS headers where appropriate.
- Apply rate limiting and request body size limits.
- Ensure exception handling middleware does not return raw exception messages to clients (see [Error Responses](#error-responses)).
- Use structured logging with appropriate PII filtering; never log credentials or tokens.

> The A2AJsonRpcProcessor maps unexpected exceptions to `ProblemDetails` using `ex.Message`. In production, ensure your exception handling middleware overrides this so internal details are not returned to callers.

See: [A2A specification — Authentication and Authorization](https://a2a-protocol.org/v0.3.0/specification/#4-authentication-and-authorization)

### 2. Client Cookie Isolation

When an `HttpClient` is not supplied, `A2AClient`, `A2AHttpJsonClient`, and `A2ACardResolver` use a shared default client. The default .NET HTTP handler accepts cookies from responses and sends matching cookies with subsequent requests. In a multi-user or multi-tenant application, a cookie set by a remote agent while processing one user's operation could therefore be sent while processing another user's operation against the same matching cookie domain and path.

**Required application controls:**
- If cookies are not required, inject an `HttpClient` whose handler has `UseCookies = false`.
- If cookie-based sessions are required, use a dedicated `HttpClientHandler` and `CookieContainer` for each user or security context. Do not share or pool that handler or cookie container across security contexts.
- Apply the same isolation to `A2ACardResolver`; agent-card discovery can also receive and retain response cookies.

```csharp
// This client can be shared because it does not retain response cookies.
var httpClient = new HttpClient(new HttpClientHandler
{
    UseCookies = false
});

var cardResolver = new A2ACardResolver(agentUri, httpClient);
var client = new A2AClient(agentUri, httpClient);
```

When cookies are required, create the following objects for a single user or security context:

```csharp
var handler = new HttpClientHandler
{
    UseCookies = true,
    CookieContainer = new CookieContainer()
};

var httpClient = new HttpClient(handler);
var cardResolver = new A2ACardResolver(agentUri, httpClient);
var client = new A2AClient(agentUri, httpClient);
```

### 3. JSON Parsing Limits

The SDK uses `System.Text.Json` for all serialization and deserialization, with source-generated metadata via `A2AJsonUtilities`. STJ's default maximum depth (64) and other default limits apply.

The v1 JSON-RPC processor and the v0.3/v1 compatibility endpoint reject duplicate
property names before method dispatch, including nested objects and objects
inside arrays. Names are compared using ordinal, case-insensitive equality
within each object, so `taskId` and `TaskId` cannot supply conflicting values.
This request-wide rule also applies inside application `data` and `metadata`;
use keys that are distinct ignoring case. Reusing a name in separate objects
is allowed, and valid DTO property casing remains accepted. A syntactically
valid request with duplicates receives JSON-RPC `Invalid Request` (`-32600`)
with a null response ID; malformed JSON remains `Parse Error` (`-32700`).
Client response parsing and persistence serialization defaults are unchanged.
This validation does not replace application authentication or authorization.

**Required application controls:**
- Configure request body size limits in Kestrel / reverse proxy (e.g., `MaxRequestBodySize`).
- Enforce strict `Content-Type: application/json` on JSON-RPC endpoints.
- Be aware that oversized or deeply nested payloads can cause memory pressure or CPU spikes before limits are reached.

See: [System.Text.Json Threat Model](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.Json/docs/ThreatModel.md)

### 4. Streaming Resource Management

Streaming (Server-Sent Events via `message/stream` and `tasks/resubscribe`) uses long-lived HTTP connections. The SDK does not enforce any streaming resource limits.

**Required application controls:**
- Set concurrency limits per tenant, client, or IP.
- Configure idle timeouts and maximum stream durations in Kestrel.
- Implement backpressure and buffering limits to prevent slow-reader attacks.
- Apply a maximum event size and total streamed bytes per task.
- Redact sensitive intermediate content (e.g., LLM reasoning traces, partial PII) from streamed events before they are sent.

### 5. Webhook / Push Notification Security

When the registered card enables push notifications, the easy-path server stores
task-scoped configurations and delivers v1 `StreamResponse` events. The default
validator requires HTTPS by default, rejects userinfo/fragments and non-public addresses,
checks every DNS answer, and supports exact/wildcard host allowlists. Empty or
`*` host lists do not bypass address checks. The selected policy returns approved
IP addresses; the connector validates at connection establishment and dials those
addresses without an unchecked second resolution, preserving normal TLS/SNI.
Destinations are also revalidated before each attempt. The default HTTP client does not follow redirects or retain cookies,
and implicit proxies and factory URL logging are disabled.

`PushNotificationUrlOptions.AllowLoopback` is a default-off exception for trusted
local development. It permits HTTP/HTTPS only for `localhost` or loopback IP
literals, requires every resolved address to be loopback, and preserves host
allowlists and connection-time validation. Other private destinations remain
blocked. This exposes services on the server's loopback interface to registration
callers, and HTTP transmits configured credentials without TLS. Do not enable it
for untrusted callers. The SDK does not enable it automatically in Development;
see [local development callbacks](push-notifications.md#local-development-callbacks).

**Required application controls (agent side — sending notifications):**
- Use destination allowlists and egress firewalling as defense in depth. Custom
  handlers must preserve approved-address connection enforcement.
- Scope task and config access to the authenticated tenant/principal. The SDK
  does not introduce a tenant authorization system.
- Replace the development-only store with encrypted durable storage and apply
  quotas/retention. Use a durable outbox sender when restart loss is unacceptable.
- Preserve redirect/cookie protections when customizing HTTP handlers; explicitly
  configure trusted proxies and normal certificate validation.
- Redact destination URLs and secrets in application-level HTTP instrumentation.
- Use an ownership verification challenge before enabling notifications.
- Keep retries, queue capacity, timeouts, and shutdown drain bounded.

**Required application controls (client side — receiving notifications):**
- Authenticate `Authorization` from `AuthenticationInfo`; additionally verify
  the legacy token header when configured. A legacy token does not replace
  normative v1 authentication.
- Perform token comparison in a constant-time manner to prevent timing attacks.
- Validate that `taskId` belongs to the expected tenant/principal; ignore unknown task IDs.
- Use idempotent processing and appropriate replay protection. Timeouts can cause
  duplicate receipt even when an earlier attempt was processed successfully.

Create returns accepted secrets; get/list redact credentials and tokens without
changing stored delivery values. Deletion prevents later attempts but cannot
recall already-transmitted bytes. Registrations carry a generation-scoped
invalidation signal. The built-in HTTP sender deletes a terminal registration by
default after delivery succeeds or its retry/revalidation policy ends; hosts can
opt out with `AutoDeleteOnTerminalState = false`. Non-terminal states remain
registered, and custom senders define their own retention behavior. This cleanup
does not provide durable or exactly-once delivery, archival, or compliance
retention. The sender logs failures without changing task state.

For durable delivery replacements, see
[Implementing a durable push notification sender](durable-push-notifications.md).
Persisted delivery work and dead letters need protection for payloads and
credentials, authorized replay, and generation checks after restart. A durable
sender alone does not make task persistence and notification admission atomic.

See the [push notification guide](push-notifications.md) and
[receiver sample](../samples/PushNotificationReceiver/README.md). The sample's
exact-loopback policy is only for its owned local listener, not production.

For custom durable stores, follow
[Implementing a persistent push notification store](push-notifications.md#implementing-a-persistent-push-notification-store).
`IPushNotificationStore` holds secret-bearing configurations independently of
`ITaskStore`. Its implementation must protect credentials, preserve ownership
and generation-scoped deletion, and define retention and recovery policies.
Persisting registrations does not refresh credentials or make delivery durable.

### 6. File Handling

The SDK treats `FilePart` payloads (both `bytes` and `uri` variants) as opaque data. It does not interpret, parse, decompress, scan, or validate file content.

**Required application controls:**
- Apply size limits to base64-encoded file bytes.
- Enforce MIME type allowlists appropriate for your use case.
- Perform malware scanning where file content may be executed or displayed.
- Never auto-execute received file content.
- Treat all file URIs as untrusted: validate schemes, block internal network targets, and avoid acting as an open redirect or SSRF proxy.

### 7. Tenant Isolation

By default, the SDK does not enforce tenant boundaries. Task IDs, push notification configs, and artifacts are not inherently scoped to a caller identity. The SDK's clients serialize `Tenant` fields for interoperability with A2A servers that use them. The a2a-dotnet JSON-RPC and HTTP+JSON server bindings select handlers through host routing and clear incoming `Tenant` values before dispatch. Custom operation models are not modified.

`A2AServerOptions.TaskAuthorizationFactory` optionally supplies an `ITaskAuthorization` policy for each inbound server operation. Capture trusted caller data in the factory; do not retain a live HTTP context. The server calls `OnTaskCreatedAsync` for server-generated task IDs before execution, and `AuthorizeAsync` before existing-task reads, continuation, cancellation, subscription, and push configuration operations. The captured policy is retained in `RequestContext.TaskAuthorization` during queued and detached execution. A configured factory returning null fails closed; leaving the factory unset preserves existing behavior.

The policy's `ListTasksAsync` replaces unscoped listing. Implementations must scope tasks **before** computing pagination and counts, and bind continuation tokens to the caller and query. The policy owns persistence, identity semantics, and denial behavior; the SDK does not infer owners or trust request `Tenant` values. Custom extension operations must apply the same policy explicitly. `ContinueTaskAsync` remains a trusted server-side API whose external triggers must be authorized by the host.

**Required application controls:**
- Derive tenant context from the authenticated principal (claims, API key mapping, or mTLS identity) — never from client-supplied request fields.
- Route tenant-specific JSON-RPC and HTTP+JSON agents through tenant-specific URLs or authenticated host-application context.
- Persist tenant and principal ownership metadata alongside every task and push notification config.
- Enforce tenant scoping on every `tasks/get`, `tasks/cancel`, `tasks/resubscribe`, and push config API call.
- Use non-predictable task IDs (UUIDs) to prevent enumeration.

### 8. Task Storage and Persistence

`InMemoryTaskStore` is provided for **development and testing only**. It has no persistence, no access controls, no encryption at rest, and no retention policy.

**Required application controls for production:**
- Implement `ITaskStore` backed by a persistent store (database, distributed cache, etc.).
- Enforce encryption at rest and in transit for stored task data.
- Apply per-tenant task quotas and artifact size/count limits.
- Implement TTL-based cleanup for abandoned tasks to prevent unbounded growth.
- Control access to the backing store with least-privilege credentials.

> `DistributedCacheTaskStore` is provided as an `IDistributedCache` integration point, but configuring the cache itself (TTL, eviction, persistence) is the application's responsibility.

### 9. Agent Card Signatures

`AgentCardSigning` signs and verifies Agent Cards (A2A specification Section 8.4). The SDK checks the signature, the algorithm and the key type; deciding which keys are trusted is the application's job.

**Required application controls:**
- Resolve keys from a source you already trust for the agent's provider. The `kid` and `jku` in a card are chosen by whoever served it, and the SDK does not fetch `jku`.
- Restrict `AgentCardVerificationOptions.AllowedAlgorithms` to the algorithms your providers use.
- Never return expired or revoked keys from the resolver.
- Verify the served JSON with the `JsonElement` overload when the card may carry fields the SDK model does not define.

See: [Agent Card Signing](agent-card-signing.md)

---

## Non-Goals

The SDK does not guarantee, and cannot provide, protection for:

| Non-goal | Explanation |
|----------|-------------|
| Tenant isolation correctness | Tenant ID and isolation strategy are entirely application-defined. |
| Prompt injection / cross-agent instruction smuggling | Requires application-level control design (e.g., approval gates, tool permission isolation). Treat all remote agent outputs as untrusted. |
| Complete webhook egress safety (SSRF) | Default HTTPS/public-address checks reduce risk; applications still need allowlists and egress controls. |
| Data retention, archival, or lifecycle compliance | No retention requirement is specified by the SDK; applications must implement their own policy. |

---

## Trust Boundaries Summary

| Boundary | What the SDK does | What the application must do |
|----------|------------------|------------------------------|
| Network (Client ↔ Agent HTTP) | Routes and dispatches JSON-RPC; maps errors to ProblemDetails; uses a shared default `HttpClient` when none is supplied | Authenticate, authorize, enforce HTTPS, rate-limit, size-limit, and disable or isolate cookies |
| Streaming (SSE) | Writes incremental events to the response stream | Concurrency limits, idle timeouts, backpressure, content redaction |
| Webhooks (Agent → Client callback) | Capability-gated storage, approved-address connection policy, bounded attempts, redaction, and deletion cancellation | Tenant scoping, egress controls, receiver auth/idempotency, retention, durable encrypted replacements |
| Tenant isolation | Clients serialize standard request `Tenant` fields; a2a-dotnet HTTP servers ignore them before dispatch and do not authorize or scope resources | Scope every task and config operation to authenticated identity and route HTTP requests to the correct agent |
| Storage | Provides `ITaskStore` interface + `InMemoryTaskStore` (dev only) | Production store, encryption, quotas, TTL cleanup |
| Agent Card signatures | Canonicalizes cards (RFC 8785), signs, and verifies signature, algorithm and key type | Choose trusted keys per provider, restrict algorithms, reject expired or revoked keys |

---

## Error Responses

`A2AException` messages are intentionally returned to clients as protocol-level error details (they represent expected protocol errors such as unknown task IDs or invalid request formats).

Unexpected exceptions are currently mapped to `ProblemDetails` using `ex.Message`. **Ensure your production exception handling middleware replaces or sanitizes this** so that internal exception messages, stack traces, connection strings, or secrets are never returned to callers.

---

## References

- [A2A Protocol Specification — Authentication and Authorization](https://a2a-protocol.org/v0.3.0/specification/#4-authentication-and-authorization)
- [A2A Protocol Specification — Security Considerations](https://a2a-protocol.org/v0.3.0/specification/#102-security-considerations-summary)
- [A2A Protocol Specification — Agent Card Security](https://a2a-protocol.org/v0.3.0/specification/#54-security-of-agent-cards)
- [A2A Streaming and Push Notifications — Security Considerations](https://a2a-protocol.org/v0.3.0/topics/streaming-and-async/#security-considerations-for-push-notifications)
- [A2A Enterprise Implementation Guide](https://a2a-protocol.org/v0.3.0/topics/enterprise-ready/)
- [System.Text.Json Threat Model](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Text.Json/docs/ThreatModel.md)
- [ASP.NET Core Security Documentation](https://docs.microsoft.com/aspnet/core/security/)
- [Kestrel — Request limits](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/options)
