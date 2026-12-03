# Observability Design

## Overview

The SDK emits OpenTelemetry-compatible traces, metrics, and logs through the BCL `ActivitySource` and `Meter` APIs. The SDK provides the signal names and instrumentation; the consuming app wires exporters through the Microsoft OpenTelemetry distro.

`Microsoft.Teams.Core` owns the low-level turn pipeline, the outbound client signals (`conversation_client`, `user_token_client`), and the signals for the bot's configured credentials. `Microsoft.Teams.Apps` owns router, state, OAuth, and file download signals. `Microsoft.Teams.Apps` also depends on `OpenTelemetry.Api` so it can write baggage for Agent365 scenarios.

## Signal names

| Layer | Source / Meter | Main signals |
|---|---|---|
| Core | `Microsoft.Teams.Core` | `turn`, `middleware`, `auth.outbound`, `conversation_client`, `user_token_client`; `teams.activities.received`, `teams.turn.duration`, `teams.handler.errors`, `teams.middleware.duration`, `teams.outbound.calls`, `teams.outbound.errors`, `teams.outbound.duration`, `teams.auth.credentials`, `teams.auth.app_token.client_secret_sharepoint` |
| Apps | `Microsoft.Teams.Apps` | `handler`, `state`, `oauth`, `auth.outbound`, `files.download`, `team_client`, `meeting_client`; `teams.handler.dispatched`, `teams.handler.duration`, `teams.handler.failures`, `teams.handler.unmatched`, `teams.oauth.operations`, `teams.oauth.operation.duration`, `teams.oauth.errors`, `teams.files.download.requests` |

## Spans

The HTTP-server span from ASP.NET Core is the parent of `turn`. Outbound HTTP-client spans are children of `auth.outbound` and `conversation_client`. The Apps `handler` span nests inside `turn`.

| Span | Where it starts | Notes |
|---|---|---|
| `turn` | `BotApplication.ProcessAsync` | Sets activity/conversation tags |
| `middleware` | `TurnMiddleware.RunPipelineAsync` | One span per middleware |
| `conversation_client` | `ConversationClient` | Covers all conversation operations (send/update/delete, members, history, upload, reactions, create conversation) |
| `user_token_client` | `UserTokenClient` | Covers token service operations |
| `handler` | `Router.DispatchAsync` / `DispatchWithReturnAsync` | Covers matched route execution; `handler.type` is the route name |
| `state` | `TurnStateLoader` | Covers load/save/delete (disambiguated by `operation` tag) |
| `auth.outbound` | `BotAuthenticationHandler` | Covers token acquisition |
| `files.download` | `FileDownloader` | One file download from a personal file's download URL on a bot or agentic app instance turn: getting the bot's or the agentic app instance's SharePoint token and the request, up to the response headers |
| `auth.outbound` | `FileDownloader` | Getting the SharePoint token inside `files.download`: the bot's, or on an agentic app instance's turn the agentic app instance's own. Only when a token is requested: not when the bot has no SharePoint credential, the turn isn't from Teams, there's no tenant ID, or an agentic recipient has no agentic app ID |
| `oauth` | `OAuthFlow` | Covers sign-in, sign-out, token exchange, verify-state, signin-failure, and connection status (disambiguated by `oauth.operation` tag) |
| `team_client` | `TeamClient` | Covers Teams API calls (`/v3/teams/...`) |
| `meeting_client` | `MeetingClient` | Covers Meetings API calls (`/v1/meetings/...`) |

## Tags

Tags are custom properties attached to spans and metrics (for example, `customDimensions` in Application Insights).

| Tag | Used on | Purpose |
|---|---|---|
| `client` | Core outbound spans/metrics; team/meeting client spans | Distinguishes caller (`conversation`, `user_token`, `team`, `meeting`) |
| `operation` | Core outbound spans/metrics; state span | Distinguishes API or state operation within a client/span |
| `handler.type` | `handler` span and handler metrics | Route name selected by router |
| `activity.type` | Turn and unmatched-handler telemetry | Activity category (message, invoke, etc.) |
| `invoke.name` | `teams.handler.unmatched` (invoke path) | Invoke verb/name when no route matched |
| `oauth.operation` | `oauth` span and OAuth metrics | OAuth flow step (`signin`, `get_token`, `verify_state`, etc.) |
| `oauth.result` | `oauth` span and OAuth operation metric | Outcome (`token_found`, `token_not_found`, `operation_succeeded`, etc.) |
| `service.url` | Outbound client spans | Target Bot Service/Token Service endpoint host |
| `auth.flow` | `auth.outbound` spans | `app_only`, `managed_identity`, or `agentic`. Always `app_only` for a file download |
| `auth.scope` | `auth.outbound` spans | The scope requested. For a file download it's the SharePoint host's, for example `https://contoso.sharepoint.com/.default` |
| `auth.credential.use` | `teams.auth.credentials`; the download's `auth.outbound` span | Which credential: `main` for the bot's own tokens, `sharepoint` for file downloads |
| `auth.credential.kind` | `teams.auth.credentials`; `files.download` and its `auth.outbound` span; `teams.files.download.requests` | `client_secret`, `certificate`, `federated_identity`, `managed_identity`, `agentic_app` (an agentic app instance's own token, on `files.download` only), or `none` |
| `auth.certificate.source` | `teams.auth.credentials`, for a certificate | Where the certificate comes from: `pem`, `pfx`, `base64`, `store`, `key_vault`, or `other` |
| `auth.tenant.source` | The download's `auth.outbound` span | Where the tenant came from: `attachment`, or `conversation` when the attachment has none |
| `auth.token.result` | The download's `auth.outbound` span | `acquired`, `none` when the request returned no token, or `failed` |
| `auth.error.code` | The download's `auth.outbound` span, when the request failed | Entra's error code, for example `AADSTS700016` |
| `auth.token.cached_secret_dropped` | The download's `auth.outbound` span | `true` when the cache held a token issued for a client secret, so it was dropped and a new one requested |
| `files.download.token` | `files.download` span on a bot turn; `teams.files.download.requests` | `sent` or `not_sent` |
| `files.download.no_token_reason` | Same, when no token was sent | `no_credential`, `credential_failed`, `client_secret_token`, or `unexpected_activity` (not from Teams, a download URL that isn't on SharePoint or OneDrive, no tenant ID, or an agentic recipient with no agentic app ID). The same reasons as `FileSharePointTokenReason` |
| `files.download.url.pre_authorized` | Same | Whether the download URL is pre-authorized |
| `files.download.stopped` | Same | `true` when there was no token and the URL isn't pre-authorized, so no request was sent and the download threw `FileSharePointTokenException`. Otherwise `false` |
| `http.response.status_code` | Same, when a response arrived | The download's HTTP status |
| `files.download.url.expired` | `files.download` span on a bot turn; `teams.files.download.requests`. Only after a `401` or `403`, pre-authorized or not | `true` when the URL's expiry has passed by the bot's clock, `false` when it's still in the future, `unknown` when the URL's expiry can't be read. With no token sent, `true` and `unknown` throw `FileUrlExpiredException` and `false` throws `FileAccessException`. With a token sent, only `true` throws `FileUrlExpiredException`. A string, because `unknown` isn't a boolean |
| `files.download.error_reason` | `files.download` span on a bot turn; `teams.files.download.requests`. When the response's status wasn't a success, or the request failed before a response arrived | `expired`, `refused`, `not_found`, `throttled`, or `failed`. `cancelled` when the caller cancelled before a response arrived, and `network` when the request failed before a response for any other reason, such as a connection failure or a timeout |
| `files.download.error_code` | `files.download` span only, when the error response was a small JSON body with `error.code` | The service's error code. Not on the counter, whose tags have to stay low-cardinality |

### Span hierarchy per turn

```
HTTP server span (auto, ASP.NET Core)
└─ turn (Core)
   ├─ middleware [0..n] (Core)
   ├─ handler (Apps, when using TeamsBotApplication)
   │  ├─ state [0..n] (Apps, when state is enabled; operation in `operation` tag)
   │  ├─ oauth [0..n] (Apps, when OAuth flow is used; operation in `oauth.operation` tag)
   │  │  ├─ user_token_client (Core)
   │  │  │  ├─ auth.outbound (Core)
   │  │  │  │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
   │  │  │  └─ HTTP client span (auto, Bot Framework Token Service)
   │  │  └─ conversation_client (Core, for OAuth-card send path)
   │  │     ├─ auth.outbound (Core)
   │  │     │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
   │  │     └─ HTTP client span (auto, Bot Service API)
   │  └─ files.download [0..n] (Apps, a personal file's download on a bot or agentic app instance turn)
   │     ├─ auth.outbound (Apps, the bot's or the agentic app instance's SharePoint token; only when one is requested)
   │     │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
   │     └─ HTTP client span (auto, the file's download URL; not when the download was stopped)
   ├─ team_client [0..n] (Apps, Teams API client)
   │  ├─ auth.outbound (Core)
   │  │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
   │  └─ HTTP client span (auto, Bot Service API /v3/teams)
   ├─ meeting_client [0..n] (Apps, Meetings API client)
   │  ├─ auth.outbound (Core)
   │  │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
   │  └─ HTTP client span (auto, Bot Service API /v1/meetings)
   ├─ conversation_client [0..n] (Core, send/update/delete/members/history/upload/reactions/create)
   │  ├─ auth.outbound (Core)
   │  │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
   │  └─ HTTP client span (auto, Bot Service API)
   └─ user_token_client [0..n] (Core, token APIs)
      ├─ auth.outbound (Core)
      │  └─ HTTP client span (auto, token acquisition endpoint; when network token fetch occurs)
      └─ HTTP client span (auto, Bot Framework Token Service)
```

## Metrics

Core records turn and outbound client metrics. Apps records router and OAuth metrics. Error counters are only incremented for unexpected failures; protocol fallbacks like "no token yet" are recorded as normal OAuth outcomes, not errors.

`team_client` and `meeting_client` spans are Apps-level, but their outbound counters/histograms are recorded in Core `teams.outbound.*` with `client=team|meeting`, so customers can query one outbound metric family across Conversation, UserToken, Team, and Meeting clients.

The credential and file download metrics:

| Metric | Layer | What it records |
|---|---|---|
| `teams.auth.credentials` | Core | A gauge, always 1, with a point for the bot's own tokens (`auth.credential.use=main`) and one for file downloads (`auth.credential.use=sharepoint`). Each has `auth.credential.kind`, and `auth.certificate.source` for a certificate. Set when the host starts, or on the first file download if the host never ran the startup check. In an app with several bots, each distinct set of tags is one point, so bots configured the same way share their points, as in TypeScript and Python |
| `teams.auth.app_token.client_secret_sharepoint` | Core | Tokens issued for a client secret that `GetAppTokenAsync` returned for a SharePoint scope. SharePoint doesn't support tokens issued for a client secret for file downloads. No tags |
| `teams.files.download.requests` | Apps | Requests the file helpers sent to a personal file's download URL, plus downloads stopped because there was no token for a URL that isn't pre-authorized (`files.download.stopped=true`). Same tags as the bot turn's `files.download` span, apart from `files.download.error_code`. Recorded even when no response arrived |

None of these, and none of the download spans' tags, holds a secret, a token, a URL, a certificate's path, or a thumbprint. The download's `auth.outbound` span has `auth.scope`, which names the SharePoint host. A failed token request is recorded as an exception on that span, like other failed spans. Its message is the reason event 63 logs: Entra's error text, which names the app's ID and can identify the certificate, or, when the certificate file is missing, the file's path. It never holds a secret or a token. When a download is stopped, `files.download` records `FileSharePointTokenException`. Its message doesn't name the URL, the tenant, or a token, but a failed token request is its inner exception, so the same Entra text is in that span's `exception.stacktrace`. A download that got an error status records `FileUrlExpiredException`, `FileAccessException`, or `FileDownloadException`. None of their messages names the URL. `FileDownloadException`'s gives the status and the service's error code.

## Logs

Logs are already trace-correlated through the OTel distro. `BotApplication` adds turn-scoped fields such as activity type, activity id, service URL, and MSCV to the log scope, so no extra logging plumbing is needed.

The token provider logs which credentials the bot uses, under the `Microsoft.Teams.Core.Hosting.BotTokenProvider` category:

| Event | Level | When |
|---|---|---|
| 64 | Debug | When the host starts: the credential the bot uses for its own tokens |
| 65 | Debug | When the host starts: the credential file downloads use. Not logged when that's a certificate that didn't load, which 67 reports |
| 66 | Warning | When the host starts: there's no credential for file downloads, and how to add one |
| 67 | Error | When the host starts: a certificate in the config didn't load, and why |
| 69 | Debug | When the host starts: the check itself failed |
| 63 | Warning | Once: a file download couldn't get a SharePoint token, so only pre-authorized download URLs are fetched and other downloads fail |
| 68 | Warning | Once: `GetAppTokenAsync` returned a token issued for a client secret for a SharePoint scope. Points to the file helpers |

The client the file helpers use redacts every header value in `Microsoft.Extensions.Http`'s logs, because its requests can carry the bot's SharePoint token, a Graph token, or the Bot API token for inline images. On .NET 8, those logs include header values at Trace unless the client redacts them.

## Agent365 baggage

For Agent365, Apps ships `TeamsBaggageBuilder`. It reads Teams activity data directly and writes the required baggage into `OpenTelemetry.Baggage.Current`.

This is intentionally **not** built on `ITurnContext`: Teams handlers receive `Context<TeamsActivity>`, not `ITurnContext`, and the Teams activity model does not have Agent Builder's `ChannelId.Channel/SubChannel` shape. `TeamsBaggageBuilder` handles the Teams equivalents and leaves truly optional values unset.

## Consumer setup

```csharp
builder.Services.AddOpenTelemetry()
    .UseMicrosoftOpenTelemetry()
    .WithTracing(t => t
        .AddSource(CoreTelemetryNames.ActivitySourceName)
        .AddSource(TeamsBotApplicationTelemetry.ActivitySourceName))
    .WithMetrics(m => m
        .AddMeter(CoreTelemetryNames.MeterName)
        .AddMeter(TeamsBotApplicationTelemetry.MeterName));
```

The sample app is `samples/ObservabilityBot/`.
