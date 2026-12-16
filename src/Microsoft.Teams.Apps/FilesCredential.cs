// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Apps;

/// <summary>
/// Chooses which identity reads a file's bytes, for the current inbound activity.
/// </summary>
internal static class FilesCredential
{
    /// <summary>Whether the recipient is an agentic user's: it has an agentic user ID, or its role is <c>agenticUser</c>.</summary>
    private static bool IsAgenticUser(AgenticIdentity? agenticIdentity, string? recipientRole)
        => !string.IsNullOrEmpty(agenticIdentity?.AgenticUserId)
            || string.Equals(recipientRole, "agenticUser", StringComparison.OrdinalIgnoreCase);

    // `role` isn't a typed property, so it is read from the extension data: a JSON string from the wire, or a string set in code.
    internal static string? ReadRole(ChannelAccount? recipient)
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
    /// Choose which identity reads a file's bytes, for the current inbound activity.
    /// <para>An Agentic User reads as itself, never the app token: an app-only token sees what the app may read tenant-wide, a different set from what was shared with the agent, so it would 403 on exactly the files the agent was given.</para>
    /// <para>The token is resolved lazily, so a turn that never touches files never acquires one.</para>
    /// <para>The actor branch here is the same three-way split the routed token pattern in <c>samples/PABot</c> performs on a <see cref="DelegatingHandler"/>. It is done per turn and passed down rather than stamped on the request, because a handler authenticates every request on its client and the pre-authorized download URL must carry no credential at all.</para>
    /// </summary>
    /// <param name="agenticIdentity">The agentic identity on the inbound activity's recipient, or <c>null</c> for an ordinary bot.</param>
    /// <param name="graphBaseUrlRoot">Graph host root, carried on the credential so a new code path cannot wire the token through and forget its destination.</param>
    /// <param name="getAppGraphToken">Acquires a Graph token for the app, or <c>null</c> when the app has no credentials.</param>
    /// <param name="getAgenticGraphToken">Acquires a Graph token for an Agentic User, or <c>null</c> when the app has no credentials or the identity is not user-backed.</param>
    /// <param name="recipientRole">The inbound activity's recipient <c>role</c>, or <c>null</c> when it has none.</param>
    internal static GraphCredential Select(
        AgenticIdentity? agenticIdentity,
        Uri? graphBaseUrlRoot,
        Func<CancellationToken, Task<string?>> getAppGraphToken,
        Func<AgenticIdentity, CancellationToken, Task<string?>> getAgenticGraphToken,
        string? recipientRole = null)
    {
        // Only the actor and how its token is fetched vary. Building the rest here means a new actor is one arm
        // rather than a third copy of the whole credential, and cannot silently omit the host root.
        GraphCredential As(FileActor actor, Func<CancellationToken, Task<string?>> token, bool agenticAppInstance = false)
            => new(actor, token, graphBaseUrlRoot) { AgenticAppInstance = agenticAppInstance };

        if (IsAgenticUser(agenticIdentity, recipientRole))
        {
            if (agenticIdentity is not null && !string.IsNullOrEmpty(agenticIdentity.AgenticAppId) && !string.IsNullOrEmpty(agenticIdentity.AgenticUserId))
            {
                return As(FileActor.AgenticUser, ct => getAgenticGraphToken(agenticIdentity, ct));
            }

            // Still the agentic user's credential, so the read stays on the Graph route and fails there before any
            // request. No credential at all would read the file as the bot.
            string missing = string.Join(" or ", new[]
            {
                string.IsNullOrEmpty(agenticIdentity?.AgenticAppId) ? "agentic app ID" : null,
                string.IsNullOrEmpty(agenticIdentity?.AgenticUserId) ? "agentic user ID" : null,
            }.OfType<string>());
            InvalidOperationException noToken = new($"agentic user recipient has no {missing}");
            return As(FileActor.AgenticUser, _ => Task.FromException<string?>(noToken));
        }

        if (agenticIdentity is not null)
        {
            return As(FileActor.AgenticUser, ct => getAgenticGraphToken(agenticIdentity, ct), agenticAppInstance: true);
        }

        // No tenant parameter is threaded through this function: the caller closes over whichever tenant it wants,
        // and Microsoft.Identity.Web resolves the authority from the named MSAL options when none is supplied.
        return As(FileActor.App, getAppGraphToken);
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
