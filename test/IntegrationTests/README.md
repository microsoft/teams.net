# Teams SDK Integration Tests

This project runs integration tests against Teams Server using bot and agentic identities.

## Prerequisites

- .NET 10 SDK
- A BAMI tenant with:
  - Bot app registration (client ID + secret)
  - Agentic app registration (client ID + secret) — optional
  - A team with at least one channel
  - At least 3 non-bot users in the test conversation (`GroupChat_ThreeMembers` needs three)
  - A regular scheduled meeting (not a channel meeting) with the bot app installed *in the meeting*
  - An OAuth connection on the Azure Bot resource named to match `TEST_CONNECTION_NAME`

## RunSettings

Tests are configured via `.runsettings` files that set environment variables. Four configurations exist:

| File | Identity | Environment |
|------|----------|-------------|
| `botid-prod.runsettings` | Bot (app-only) | Production |
| `botid-canary.runsettings` | Bot (app-only) | Canary |
| `agenticid-prod.runsettings` | Agentic | Production |
| `agenticid-canary.runsettings` | Agentic | Canary |

Place your `.runsettings` files in the `.runsettings/` directory (gitignored).

> Verify that before you write a secret into it. The ignore rule pointed at a
> pre-migration path until [#659](https://github.com/microsoft/teams.net/pull/659), so on
> older branches this directory is **not** ignored despite what this line says:
>
> ```bash
> git check-ignore -v test/IntegrationTests/.runsettings/botid-prod.runsettings
> # no output means NOT ignored — fix .gitignore first
> ```

### Required environment variables

```xml
<EnvironmentVariables>
  <!-- Azure AD App Registration -->
  <AzureAd__Instance>https://login.microsoftonline.com/</AzureAd__Instance>
  <AzureAd__TenantId>YOUR_TENANT_ID</AzureAd__TenantId>
  <AzureAd__ClientId>YOUR_CLIENT_ID</AzureAd__ClientId>
  <AzureAd__ClientCredentials__0__SourceType>ClientSecret</AzureAd__ClientCredentials__0__SourceType>
  <AzureAd__ClientCredentials__0__ClientSecret>YOUR_SECRET</AzureAd__ClientCredentials__0__ClientSecret>

  <!-- Teams Service URL -->
  <TEST_SERVICEURL>https://smba.trafficmanager.net/amer/YOUR_TENANT_ID/</TEST_SERVICEURL>

  <!-- Core test identifiers -->
  <TEST_CONVERSATIONID>19:...@thread.tacv2</TEST_CONVERSATIONID>
  <TEST_USER_ID>29:...</TEST_USER_ID>
  <TEST_TEAMID>19:...@thread.tacv2</TEST_TEAMID>
  <TEST_CHANNELID>19:...@thread.tacv2</TEST_CHANNELID>
  <!-- base64 of "0#<19:meeting_...@thread.v2>#0" -->
  <TEST_MEETINGID>MCM...</TEST_MEETINGID>
  <TEST_TENANTID>YOUR_TENANT_ID</TEST_TENANTID>

  <!-- Agentic identity (optional — set both or neither) -->
  <TEST_AGENTIC_APPID></TEST_AGENTIC_APPID>
  <TEST_AGENTIC_USERID></TEST_AGENTIC_USERID>

  <!-- Optional -->
  <!-- TEST_USER_ID_2 is read by the fixture but consumed by no test today; safe to omit.
       Multi-member tests read the live conversation roster instead. -->
  <TEST_USER_ID_2>29:...</TEST_USER_ID_2>
  <TEST_CONNECTION_NAME>aadv2</TEST_CONNECTION_NAME>
  <!-- Chat id (channelData.chat.id) of a personal conversation with the bot.
       Read only by the Threading tests, which skip when it is unset. -->
  <TEST_PERSONALCONVERSATIONID>19:...</TEST_PERSONALCONVERSATIONID>
  <!-- Chat id of an existing group with the bot or configured agentic user; group streaming cases skip when unset. -->
  <TEST_GROUPCONVERSATIONID>19:...</TEST_GROUPCONVERSATIONID>
  <!-- ID of a Purview sensitivity label published in the tenant; SensitivityLabels tests skip when unset -->
  <TEST_SENSITIVITYLABELID>defa4170-...</TEST_SENSITIVITYLABELID>
</EnvironmentVariables>
```

## Running Tests

```bash
# From the repository's test/ directory:
dotnet test IntegrationTests/IntegrationTests.csproj \
  --settings IntegrationTests/.runsettings/botid-prod.runsettings -v d

# By category
dotnet test IntegrationTests/IntegrationTests.csproj \
  --settings IntegrationTests/.runsettings/botid-prod.runsettings \
  --filter "Category=Activities"

# Exclude slow diagnostic tests
dotnet test IntegrationTests/IntegrationTests.csproj \
  --settings IntegrationTests/.runsettings/botid-prod.runsettings \
  --filter "Category!=Diagnostic"

# Streaming service sequences only, on a ring that serves streaming reply chains
dotnet test IntegrationTests/IntegrationTests.csproj \
  --settings IntegrationTests/.runsettings/botid-canary.runsettings \
  --filter "FullyQualifiedName~ThreadingTests.StreamSequence_RetainsServerIdThroughFinalCard"

# With TRX output for CI
dotnet test IntegrationTests/IntegrationTests.csproj \
  --settings IntegrationTests/.runsettings/botid-prod.runsettings \
  --logger "trx;LogFileName=botid-prod.trx"
```

### Throttling

The tenant enforces a call quota that a single full run already approaches. Running the full suite twice in quick succession produces a large batch of `TooManyRequests` / `"API calls quota exceeded"` failures that look exactly like real breakage. One observed back-to-back run reported 36 failures, 35 of which were quota errors rather than genuine problems.

- Leave roughly 10 minutes between full runs.
- When triaging any unexpected failure, grep the output for `TooManyRequests` before investigating anything else.
- While iterating on one area, use `--filter` to run just that category instead of the full suite.

### Trait Categories

| Category | Tests | Description |
|----------|-------|-------------|
| `Activities` | 14 | Send, update, delete, reply (including targeted) |
| `Members` | 11 | Get members, paged, by ID |
| `Conversations` | 11 | Create 1:1, group, channel thread |
| `Reactions` | 1 | Add and delete reactions |
| `Teams` | 6 | Get team details, channels |
| `Meetings` | 3 | Get participant, meeting details |
| `Users` | 5 | Sign-in URL and resource, token get, status, sign-out |
| `Client` | 1 | ForServiceUrl scoped client |
| `Diagnostic` | 13 | Conversation creation matrix |
| `ErrorHandling` | 3 | Error cases (compat layer) |
| `Files` | 24 | Pasted inline images and file download (`context.Files`), offline and against Graph |
| `SensitivityLabels` | 3 | Send with message and citation sensitivity labels |
| `Threading` | 20 | Reply inside a reply chain (thread), personal and channel, including a reply that quotes its root, a typing activity, a targeted reply (channel only) and a reply under a deleted root, plain and (personal only) quoting it. They send what each reply mode produces, a quoted reply for the default `Combined` and a plain one for `Thread`, without setting a mode, because `ReplyAsync` applies it before sending. Includes six streaming cases across personal/group chats and channels. Needs a ring that serves `replyChains` and streaming (canary). Personal/group cases skip when their optional chat setting is unset |

Streaming cases edit the final message to check addressability; they verify service acceptance, not Teams client thread membership or card placement.

> Not every test carries a `Category` trait. A filter naming a category that does not exist prints `No test matches the given testcase filter` and **exits 0**, so a typo looks exactly like a clean pass.

### Files tests

`FilesGraphIntegrationTests` checks which route a file is read through. An agentic user's turn reads it through Graph in personal, group chat, and channel scope, both through the downloader and through `ctx.Files`, and leaves a bot card's download URL unread. The downloader test's card takes its tenant from `AzureAd__TenantId`, so that test relies on it being set. An agentic user's turn whose card carries a sharing link reads the file through it, and when Graph refuses the link, the read falls back to the `contentUrl`; both use an organization-scoped view link the fixture creates for its seeded item, so they skip when `TEST_FILE_CONTENT_URL` names the file instead. An agentic user's turn with no agentic user ID fails before any request. The same agentic app instance with no user reads like a bot, so it doesn't list a file that has only a `contentUrl`. A bot's turn doesn't list a file with only a `contentUrl`, and a bot's expired download URL fails without reaching Graph. The agentic user's `ctx.Files` read skips unless `BotFramework__GraphBaseUrl` names the same Graph host as `TEST_GRAPH_BASEURL`; both default to `https://graph.microsoft.com`. On a bot turn the download URL is sent with the bot's SharePoint token, so a bot turn's file is never read through Graph.

The `Files` classes need different things:

- `FilesIntegrationTests` fetches Graph URLs that stand in for a file's download URL. Most send no token. The expiry tests send a placeholder token, so Graph returns a real 401, and check that the URL's expiry picks between `FileUrlExpiredException` and `FileAccessException`. Graph ignores the query parameter that makes a URL pre-authorized, so no SharePoint site, file, or real token is needed. The class gets DI from `IntegrationTestFixture`, so it still needs the full runsettings and a live conversation. These aren't Teams download URLs, so a pass doesn't show that end-to-end file receive works.
- `FilesGraphIntegrationTests` reads a file through Graph `/shares` as an agentic user, the way the SDK does on an agentic user's turn. Its agentic cases need `TEST_AGENTIC_APPID`, `TEST_AGENTIC_USERID`, and `AzureAd__ClientId`. They also need either a write scope on the agentic token, so the fixture can seed a file, or `TEST_FILE_CONTENT_URL` set to a file already shared with the agent. `TEST_GRAPH_DRIVE_ID` and `TEST_GRAPH_BASEURL` are optional. There are 12 agentic test cases, and without an Agentic User all 12 skip. `BotTurn_FileWithOnlyAContentUrl_IsNotListed` needs none of this and always runs.
- The last two tests in `FilesGraphIntegrationTests` run a bot turn through `ctx.Files` on an app with no SharePoint credential, so they need no agentic user. A download URL that isn't pre-authorized stops with `FileSharePointTokenException` before anything is sent, and a pre-authorized download URL is still fetched, without a token. Graph's `$metadata` stands in for the pre-authorized URL and a `.invalid` host for the other, so no SharePoint site, file, or token is needed. They skip only when the app has a SharePoint credential: a certificate or federated identity credential entry in `AzureAd__ClientCredentials`, or `AzureAd__ClientId` with no entries, which the SDK reads as managed identity. The runsettings files configure only a client secret, so they run with all four.
- `FilesSharePointTokenIntegrationTests` checks that on a bot turn whose app has a certificate or federated identity credential, a download URL that needs the bot's token is sent with the bot's SharePoint token. The token is real: `ctx.Files` picks the app's SharePoint credential, and the download helper requests the token for `https://{host}/.default` in the conversation's tenant. The test decodes the token itself and checks that its audience is SharePoint and that `tid` is the tenant. The download request never leaves the process: a stand-in handler answers it, so no SharePoint site or file is needed. It skips unless all of these are set, so it skips with the four runsettings files:

  ```xml
  <!-- An https SharePoint root in the bot's tenant -->
  <TEST_SHAREPOINT_ROOT>https://contoso.sharepoint.com</TEST_SHAREPOINT_ROOT>
  <!-- The ID (a GUID) of the tenant that owns that root -->
  <AzureAd__TenantId>YOUR_TENANT_ID</AzureAd__TenantId>
  <AzureAd__ClientId>YOUR_CLIENT_ID</AzureAd__ClientId>
  <!-- A certificate. Index 1 keeps the client secret at index 0. -->
  <AzureAd__ClientCredentials__1__SourceType>StoreWithThumbprint</AzureAd__ClientCredentials__1__SourceType>
  <AzureAd__ClientCredentials__1__CertificateStorePath>CurrentUser/My</AzureAd__ClientCredentials__1__CertificateStorePath>
  <AzureAd__ClientCredentials__1__CertificateThumbprint>YOUR_THUMBPRINT</AzureAd__ClientCredentials__1__CertificateThumbprint>
  <!-- Or a federated identity credential from a managed identity, in place of the certificate:
  <AzureAd__ClientCredentials__1__SourceType>SignedAssertionFromManagedIdentity</AzureAd__ClientCredentials__1__SourceType>
  <AzureAd__ClientCredentials__1__ManagedIdentityClientId>YOUR_MANAGED_IDENTITY_CLIENT_ID</AzureAd__ClientCredentials__1__ManagedIdentityClientId>
  -->
  ```

  With these settings the app has a SharePoint credential, so the two bot-turn tests in `FilesGraphIntegrationTests` skip.

  Its second test runs an agentic app instance's turn the same way and checks that the download URL is sent with the agentic app instance's own SharePoint token: `aud` is SharePoint, `tid` is the tenant, and `appid` is the agentic app instance, not the bot. It needs only a client secret, so it needs `TEST_SHAREPOINT_ROOT`, `TEST_AGENTIC_APPID`, `AzureAd__TenantId`, `AzureAd__ClientId` and any entry in `AzureAd__ClientCredentials`, and skips without them.

  Its third test runs a turn that isn't from Teams and checks that a download URL that isn't pre-authorized stops with `FileSharePointTokenException` and reason `UnexpectedActivity` before anything is sent. It needs only `AzureAd__ClientId`.

## Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| Many unrelated tests fail with `TooManyRequests` / `"API calls quota exceeded"` | Tenant quota exhausted by consecutive runs | Wait ~10 minutes and re-run. These are not real failures. |
| Every test fails during fixture initialization with an `AADSTS` error | Tenant expired or credentials wrong | Re-provision the tenant and regenerate the runsettings |
| Fixture throws `... environment variable not set` | A required variable is missing; `TEST_MEETINGID` and `TEST_TENANTID` are required even for unrelated categories | Populate the runsettings fully |
| `GroupChat_*` fail on `Assert.NotNull` before any API call | Conversation has fewer than 3 non-bot members | Add users to the channel |
| Meetings tests return `404 ConversationNotFound` | `TEST_MEETINGID` is wrong, stale, or a placeholder | Re-encode from the current meeting thread ID |
| Meetings tests return `403 BotNotInConversationRoster` | App is not installed in the meeting | Install it in the meeting, then message the bot in the meeting chat |
| `Meetings_GetByIdAsync` returns `403 NotEnoughPermissions` | Manifest lacks RSC `OnlineMeeting.ReadBasic.Chat` | Add the RSC permission, bump the manifest version, reinstall in the meeting |
| `Users_GetSignInResourceAsync` returns `400 Could not find Connection Setting` | OAuth connection missing on the Azure Bot resource | Create a connection named to match `TEST_CONNECTION_NAME` |
| A filtered run reports "No test matches" and exits 0 | Category name does not exist | Check the [Trait Categories](#trait-categories) table |

## Architecture

- **`IntegrationTestFixture`** — Shared xUnit fixture that configures DI, acquires auth tokens, and caches conversation members (to avoid 429 throttling).
- Tests use `IClassFixture<IntegrationTestFixture>` so auth + member lookup happens once per test class.
- **`GraphFilesFixture`** — Fixture for `FilesGraphIntegrationTests` only. It acquires an agentic user's Graph token and seeds or finds a file, and makes no Teams API calls. It never throws: when it can't prepare, it records why and the tests skip.
- **`FilesSharePointTokenIntegrationTests`** — Uses no fixture. It builds its own app only once its settings are present, so it can skip before anything is configured.
- Parallelization is disabled (`xunit.runner.json`) since tests share the same conversation.

## Known Limitations

- **Expected skips**: tests are skipped by design via `Skip.If` guards (paged members and reactions on canary, widgets off canary, personal/group-chat threading without their configured chat IDs, Files without Graph access, `SensitivityLabels` without `TEST_SENSITIVITYLABELID`). Skips are not failures. The suite lists 122 tests, and the number skipped depends on the tenant and ring, so a correctly provisioned tenant should report 0 failed.

  [Files tests](#files-tests) says when each `Files` class skips. With an agentic user configured, `FilesGraphIntegrationTests` also skips 9 of its 10 agentic cases when its fixture gets a Graph token but can't seed or find a file, and all 10 when it gets no token. When the token carries no `Files.*` or `Sites.*` scope, the one that's left, `AgenticUser_GraphToken_CarriesAFileCapableScope`, fails rather than skips, so a blueprint with no Graph file permission shows up as a failure.
- **Agentic identity**: Targeted activities, paged members, and reactions return 500/404 with agentic identity. These are service-side limitations pending investigation.
- **Group chat creation**: Bot-only identity cannot create group chats with `IsGroup=true` + multiple members via the conversations API.
- **User token tests**: `SignIn` and `Users` token tests are skipped when agentic identity is configured (not supported).
- **BAMI tenant expiration**: Test resources expire every few months. Re-provision and update runsettings when the tenant rotates.

## Cross-SDK Runbook

For provisioning, secret rotation, tenant renewal, and troubleshooting across all SDKs, see the shared runbook:

👉 [Integration Test Runbook](https://dev.azure.com/DomoreexpGithub/Github_Pipelines/_wiki/wikis/Github%20Pipelines%20Wiki/1/Teams-SDK-Integration-Test-Runbook) (internal only)
