// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Core.Diagnostics;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Apps;

/// <summary>
/// Chooses which identity reads a file's bytes, for the current inbound activity.
/// </summary>
internal static class FilesCredential
{
    /// <summary>
    /// Whether the recipient's agentic IDs make it an agentic user: it has both an agentic app ID and an agentic user ID.
    /// <para>The agentic user's Graph token is requested with exactly these two IDs. An agentic app instance has no agentic user ID, so it isn't one.</para>
    /// </summary>
    private static bool IsAgenticUser(AgenticIdentity identity)
        => !string.IsNullOrEmpty(identity.AgenticAppId) && !string.IsNullOrEmpty(identity.AgenticUserId);

    /// <summary>
    /// Whether the inbound activity is an agentic user's turn: its recipient has an agentic user ID, or its <c>role</c> is <c>agenticUser</c>.
    /// <para>Either one is enough, so a turn whose <c>role</c> is missing still counts. Requiring both would send that turn down the bot path, which reads the file as the bot.</para>
    /// <para>An agentic app instance acting as itself has neither, so it isn't one.</para>
    /// </summary>
    /// <param name="recipient">The inbound activity's recipient.</param>
    internal static bool IsAgenticUserTurn(ChannelAccount? recipient)
        => !string.IsNullOrEmpty(recipient?.AgenticUserId)
            || string.Equals(ReadRole(recipient), "agenticUser", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the inbound activity is an agentic app instance's turn: it isn't an agentic user's turn, and its recipient has an agentic app ID, or its <c>role</c> is <c>agenticAppInstance</c>.
    /// <para>Either one is enough, so a turn whose recipient lacks the agentic app ID still counts, and gets no SharePoint token rather than the bot's.</para>
    /// </summary>
    /// <param name="recipient">The inbound activity's recipient.</param>
    internal static bool IsAgenticAppInstanceTurn(ChannelAccount? recipient)
        => !IsAgenticUserTurn(recipient)
            && (!string.IsNullOrEmpty(recipient?.AgenticAppId)
                || string.Equals(ReadRole(recipient), "agenticAppInstance", StringComparison.OrdinalIgnoreCase));

    // `role` isn't a typed property, so it is read from the extension data: a JSON string from the wire, or a string set in code.
    private static string? ReadRole(ChannelAccount? recipient)
    {
        if (recipient?.Properties is null || !recipient.Properties.TryGetValue("role", out object? role))
        {
            return null;
        }

        return role switch
        {
            string value => value,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
    }

    /// <summary>
    /// Choose which identity reads a file's bytes through Graph, for the current inbound activity.
    /// <para>An Agentic User reads as itself, never the app token: an app-only token sees what the app may read tenant-wide, a different set from what was shared with the agent, so it would 403 on exactly the files the agent was given.</para>
    /// <para>On an agentic user's turn whose recipient lacks the agentic app ID or the agentic user ID, the credential is still the agentic user's but has no token, so the read fails with <see cref="FileCredentialException"/> before any request. It never falls back to the app's token, and the file is never read as the bot.</para>
    /// <para>Any other turn, including an agentic app instance's, gets no Graph credential: only an agentic user reads files through Graph, and the app's token would read as a different identity.</para>
    /// <para>The token is resolved lazily, so a turn that never touches files never acquires one.</para>
    /// <para>The actor branch here is the same three-way split the routed token pattern in <c>samples/PABot</c> performs on a <see cref="DelegatingHandler"/>. It is done per turn and passed down rather than stamped on the request, because a handler authenticates every request on its client, and each file path sends its own token, or none.</para>
    /// </summary>
    /// <param name="agenticIdentity">The agentic identity on the inbound activity's recipient, or <c>null</c> for an ordinary bot.</param>
    /// <param name="agenticUserTurn">Whether the inbound activity is an agentic user's turn; see <see cref="IsAgenticUserTurn"/>.</param>
    /// <param name="graphBaseUrlRoot">Graph host root, carried on the credential so a new code path cannot wire the token through and forget its destination.</param>
    /// <param name="getAgenticGraphToken">Acquires the agentic user's Graph token, or <c>null</c> when the app has no credentials. Called only for an agentic user.</param>
    /// <returns>The agentic user's credential on an agentic user's turn, otherwise <c>null</c>: any other turn reads files from their download URL.</returns>
    internal static GraphCredential? Select(
        AgenticIdentity? agenticIdentity,
        bool agenticUserTurn,
        Uri? graphBaseUrlRoot,
        Func<AgenticIdentity, CancellationToken, Task<string?>> getAgenticGraphToken)
    {
        // Only the actor and how its token is fetched vary. Building the rest here means a new actor is one arm
        // rather than a third copy of the whole credential, and cannot silently omit the host root.
        GraphCredential As(FileActor actor, Func<CancellationToken, Task<string?>> token)
            => new(actor, token, graphBaseUrlRoot);

        if (!agenticUserTurn)
        {
            return null;
        }

        if (agenticIdentity is not null && IsAgenticUser(agenticIdentity))
        {
            return As(FileActor.AgenticUser, ct => getAgenticGraphToken(agenticIdentity, ct));
        }

        // Still the agentic user's credential, so the read stays on the Graph route and fails there before any
        // request. No credential at all would read the file as the bot.
        string missing = string.Join(" and ", new[]
        {
            string.IsNullOrEmpty(agenticIdentity?.AgenticAppId) ? "agentic app ID" : null,
            string.IsNullOrEmpty(agenticIdentity?.AgenticUserId) ? "agentic user ID" : null,
        }.OfType<string>());
        InvalidOperationException noToken = new($"the activity is an agentic user's turn but its recipient has no {missing}, so no token was requested");
        return As(FileActor.AgenticUser, _ => Task.FromException<string?>(noToken));
    }

    /// <summary>
    /// Build the credential that sends an app-only SharePoint token to a personal file's download URL, for the current inbound activity.
    /// <para>A bot's turn sends the bot's own token. An agentic app instance's turn sends the agentic app instance's own token, never the bot's, and gets none when its recipient has no agentic app ID.
    /// An agentic user's turn gets none, because its files are read through Graph with the agentic user's token, and so does a turn whose recipient has an agentic ID but no agentic app ID, such as a blueprint ID alone.</para>
    /// <para>Only a Teams turn gets one, including a Teams sub-channel such as <c>msteams:COPILOT</c>. On any other channel the sender controls the attachment, so the token could be sent to any SharePoint file the bot can read.</para>
    /// <para>The token is resolved lazily, so a turn that never downloads a file never acquires one.</para>
    /// </summary>
    /// <param name="channelId">The inbound activity's <c>channelId</c>.</param>
    /// <param name="recipient">The inbound activity's recipient.</param>
    /// <param name="tenantId">The activity's tenant, used when the attachment carries no <c>tenantId</c>.</param>
    /// <param name="getSharePointToken">Acquires the bot's SharePoint token for a scope in a tenant, or <c>null</c> when the bot has no credential for file downloads.</param>
    /// <param name="getSharePointCredentialKind">Resolves the kind of credential behind <paramref name="getSharePointToken"/>, for telemetry.</param>
    /// <param name="getAgenticSharePointToken">Acquires an agentic app instance's own SharePoint token for a scope, agentic app ID and tenant. Called only on an agentic app instance's turn.</param>
    internal static SharePointCredential? SelectSharePoint(
        string? channelId,
        ChannelAccount? recipient,
        string? tenantId,
        Func<string, string?, CancellationToken, Task<string?>> getSharePointToken,
        Func<Task<string?>> getSharePointCredentialKind,
        Func<string, string, string?, CancellationToken, Task<string?>> getAgenticSharePointToken)
    {
        if (!IsTeamsChannel(channelId) || IsAgenticUserTurn(recipient))
        {
            return null;
        }

        if (IsAgenticAppInstanceTurn(recipient))
        {
            string? agenticAppId = recipient?.AgenticAppId;

            if (string.IsNullOrEmpty(agenticAppId))
            {
                return null;
            }

            return new SharePointCredential(
                (scope, tenant, ct) => getAgenticSharePointToken(scope, agenticAppId, tenant, ct),
                tenantId,
                () => Task.FromResult<string?>(Telemetry.AuthCredentialKinds.AgenticApp));
        }

        if (recipient?.GetAgenticIdentity() is not null)
        {
            return null;
        }

        return new SharePointCredential(getSharePointToken, tenantId, getSharePointCredentialKind);
    }

    internal static bool IsTeamsChannel(string? channelId)
    {
        if (channelId is null)
        {
            return false;
        }

        int sub = channelId.IndexOf(':', StringComparison.Ordinal);
        return (sub < 0 ? channelId : channelId[..sub]) == "msteams";
    }

    /// <summary>
    /// Build the credential that reads inline images for the current activity, using the turn's Bot API token.
    /// <para>The token is resolved lazily, so a turn that never downloads an inline image never acquires one.</para>
    /// </summary>
    /// <param name="agenticIdentity">The agentic identity on the inbound activity's recipient, or <c>null</c> for an ordinary bot.</param>
    /// <param name="serviceUrl">The activity's <c>serviceUrl</c>; the token is only sent to URLs under it.</param>
    /// <param name="getBotApiToken">Acquires the turn's Bot API token, or <c>null</c> when the app has no credentials.</param>
    internal static BotApiCredential SelectInlineImage(
        AgenticIdentity? agenticIdentity,
        Uri? serviceUrl,
        Func<AgenticIdentity?, CancellationToken, Task<string?>> getBotApiToken)
    {
        // Labelled by the identity whose token is actually sent, so an access failure names the right one.
        FileActor actor = TeamsBotApplication.ReadsBotApiAsAgenticUser(agenticIdentity) ? FileActor.AgenticUser : FileActor.App;

        return new BotApiCredential(
            actor,
            async ct =>
            {
                string? value = (await getBotApiToken(agenticIdentity, ct).ConfigureAwait(false))?.Trim();
                return string.IsNullOrEmpty(value) ? null : value;
            },
            serviceUrl);
    }
}
