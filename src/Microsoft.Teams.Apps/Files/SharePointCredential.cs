// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// Supplies the app-only SharePoint token for a personal file's download URL: the bot's own, or on an agentic app instance's turn the agentic app instance's own.
/// <para>Built only for a bot's turn or an agentic app instance's turn.
/// Resolved at fetch time, so a turn that never downloads a file never acquires one.</para>
/// </summary>
internal sealed class SharePointCredential
{
    private readonly Func<string, string, CancellationToken, Task<string?>> _token;
    private readonly Func<Task<string?>>? _kind;

    /// <summary>Initializes a new instance of the <see cref="SharePointCredential"/> class.</summary>
    /// <param name="token">Acquires an app-only token for a scope in a tenant, or <c>null</c> when no token is available.</param>
    /// <param name="conversationTenantId">The conversation's tenant, used when the attachment carries no <c>tenantId</c>.</param>
    internal SharePointCredential(Func<string, string, CancellationToken, Task<string?>> token, string? conversationTenantId = null)
    {
        _token = token ?? throw new ArgumentNullException(nameof(token));
        ConversationTenantId = conversationTenantId;
    }

    /// <summary>Initializes a new instance of the <see cref="SharePointCredential"/> class that also knows the kind of credential behind the token, for telemetry.</summary>
    /// <param name="token">Acquires an app-only token for a scope in a tenant, or <c>null</c> when no token is available.</param>
    /// <param name="conversationTenantId">The conversation's tenant, used when the attachment carries no <c>tenantId</c>.</param>
    /// <param name="kind">Resolves the kind of credential behind <paramref name="token"/>. See <see cref="GetKindAsync"/>.</param>
    internal SharePointCredential(Func<string, string, CancellationToken, Task<string?>> token, string? conversationTenantId, Func<Task<string?>> kind)
        : this(token, conversationTenantId)
    {
        _kind = kind ?? throw new ArgumentNullException(nameof(kind));
    }

    /// <summary>The conversation's tenant, used when the attachment carries no <c>tenantId</c>.</summary>
    public string? ConversationTenantId { get; }

    /// <summary>Acquires an app-only token for <paramref name="scope"/> in <paramref name="tenantId"/>. <c>null</c> means no token is available.</summary>
    /// <param name="scope">The scope to acquire the token for, e.g. <c>https://contoso.sharepoint.com/.default</c>.</param>
    /// <param name="tenantId">The tenant to acquire the token in.</param>
    /// <param name="cancellationToken">A token to cancel the acquisition.</param>
    public Task<string?> GetTokenAsync(string scope, string tenantId, CancellationToken cancellationToken = default)
        => _token(scope, tenantId, cancellationToken);

    /// <summary>
    /// The kind of credential behind the token, for telemetry: <c>certificate</c>, <c>federated_identity</c>, <c>managed_identity</c>, <c>agentic_app</c> or <c>none</c>.
    /// <c>none</c> means the bot has no credential for file downloads, so no token is requested. <c>null</c> when it isn't known, as for a credential built without <c>kind</c>.
    /// </summary>
    internal Task<string?> GetKindAsync() => _kind?.Invoke() ?? Task.FromResult<string?>(null);
}
