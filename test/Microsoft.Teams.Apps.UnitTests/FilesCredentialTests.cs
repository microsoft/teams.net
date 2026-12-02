// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Microsoft.Teams.Apps.Files;
using Microsoft.Teams.Core.Schema;

namespace Microsoft.Teams.Apps.UnitTests;

public class FilesCredentialTests
{
    private static readonly AgenticIdentity Agentic = new()
    {
        AgenticAppId = "agentic-app-1",
        AgenticUserId = "agentic-user-1",
        TenantId = "tenant-1",
    };

    private static Task<string?> Token(string? value) => Task.FromResult(value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivesNoCredential_OnABotTurn(bool agenticIdentity)
    {
        // A bot turn reads files from their download URL, so it needs no Graph token.
        bool agenticTokenRequested = false;

        GraphCredential? credential = FilesCredential.Select(
            agenticIdentity: agenticIdentity ? new AgenticIdentity { AgenticAppId = "agentic-app-1" } : null,
            agenticUserTurn: false,
            graphBaseUrlRoot: null,
            getAgenticGraphToken: (_, _) =>
            {
                agenticTokenRequested = true;
                return Token("agentic-token");
            });

        Assert.Null(credential);
        Assert.False(agenticTokenRequested);
    }

    [Fact]
    public async Task ReadsAsTheAgenticUser_WhenTheIdentityIsAnAgenticUser()
    {
        // Agentic has an agentic app ID and an agentic user ID, and no blueprint ID.
        // The seam every other file test assumes. Supplying a credential directly, as those tests do, would leave
        // them all passing even if this branch were inverted, and the resulting failure would look like a consent
        // problem rather than a wrong-identity problem.
        bool agenticTokenRequested = false;

        GraphCredential? credential = FilesCredential.Select(
            Agentic,
            agenticUserTurn: true,
            graphBaseUrlRoot: null,
            getAgenticGraphToken: (_, _) =>
            {
                agenticTokenRequested = true;
                return Token("agentic-token");
            });

        Assert.NotNull(credential);
        Assert.Equal(FileActor.AgenticUser, credential.Actor);
        Assert.Equal("agentic-token", await credential.GetTokenAsync());
        Assert.True(agenticTokenRequested);
    }

    [Theory]
    [InlineData("agentic-app-1", null)] // an agentic app instance with no user
    [InlineData(null, null)] // a blueprint alone
    [InlineData("", "")] // empty IDs
    public void GivesNoCredential_ToARecipientThatIsNotAnAgenticUser(string? agenticAppId, string? agenticUserId)
    {
        // It has no Graph token of its own.
        bool agenticTokenRequested = false;

        GraphCredential? credential = FilesCredential.Select(
            new AgenticIdentity
            {
                AgenticAppBlueprintId = "blueprint-1",
                AgenticAppId = agenticAppId,
                AgenticUserId = agenticUserId,
                TenantId = "tenant-1",
            },
            agenticUserTurn: false,
            graphBaseUrlRoot: null,
            getAgenticGraphToken: (_, _) =>
            {
                agenticTokenRequested = true;
                return Token("agentic-token");
            });

        Assert.Null(credential);
        Assert.False(agenticTokenRequested);
    }

    [Fact]
    public async Task ReportsNoToken_ForAnAgenticUserWhoseTokenResolvesEmpty()
    {
        GraphCredential? credential = FilesCredential.Select(
            Agentic,
            agenticUserTurn: true,
            graphBaseUrlRoot: null,
            getAgenticGraphToken: (_, _) => Token(null));

        Assert.NotNull(credential);
        Assert.Equal(FileActor.AgenticUser, credential.Actor);
        Assert.Null(await credential.GetTokenAsync());
    }

    [Fact]
    public async Task PassesTheAgenticIdentityThroughUnchanged()
    {
        AgenticIdentity? seen = null;

        await FilesCredential.Select(
            Agentic,
            agenticUserTurn: true,
            graphBaseUrlRoot: null,
            getAgenticGraphToken: (identity, _) =>
            {
                seen = identity;
                return Token("agentic-token");
            })!.GetTokenAsync();

        Assert.Same(Agentic, seen);
    }

    [Fact]
    public void CarriesTheGraphHostRootAlongsideTheToken()
    {
        // Keeping the token and its destination on one object removes the failure mode where a new code path wires
        // one through and forgets the other.
        Uri root = new("https://graph.microsoft.us");

        Assert.Equal(root, FilesCredential.Select(Agentic, true, root, (_, _) => Token("agentic-token"))!.BaseUrlRoot);
        Assert.Equal(root, FilesCredential.Select(null, true, root, (_, _) => Token("agentic-token"))!.BaseUrlRoot);
    }

    [Fact]
    public void LeavesTheHostRootUnset_WhenNoneIsConfigured_SoThePublicDefaultApplies()
        => Assert.Null(FilesCredential.Select(Agentic, true, null, (_, _) => Token(null))!.BaseUrlRoot);

    [Fact]
    public void AcquiresNoToken_UntilOneIsAskedFor()
    {
        // A turn that never touches files should never pay for a token.
        bool agenticTokenRequested = false;

        Func<AgenticIdentity, CancellationToken, Task<string?>> agentic = (_, _) =>
        {
            agenticTokenRequested = true;
            return Token("agentic-token");
        };

        FilesCredential.Select(Agentic, true, null, agentic);

        Assert.False(agenticTokenRequested);
    }

    // ==================== IsAgenticUserTurn ====================

    private static ChannelAccount Recipient(string? agenticUserId = null, object? role = null)
    {
        ChannelAccount recipient = new() { Id = "bot-1", AgenticAppId = "agentic-app-1", AgenticUserId = agenticUserId };

        if (role is not null)
        {
            recipient.Properties["role"] = role;
        }

        return recipient;
    }

    [Theory]
    [InlineData("agenticUser")]
    [InlineData("AGENTICUSER")]
    [InlineData("agenticuser")]
    public void IsAnAgenticUserTurn_WhenOnlyTheRoleSaysSo(string role)
    {
        // A role on its own is enough, whether it came off the wire or was set in code.
        ChannelAccount fromWire = JsonSerializer.Deserialize<ChannelAccount>($$"""{"id":"bot-1","role":"{{role}}"}""")!;

        Assert.IsType<JsonElement>(fromWire.Properties["role"]);
        Assert.True(FilesCredential.IsAgenticUserTurn(fromWire));
        Assert.True(FilesCredential.IsAgenticUserTurn(Recipient(role: role)));
    }

    [Fact]
    public void IsAnAgenticUserTurn_WhenOnlyTheAgenticUserIdSaysSo()
    {
        // The role is not required: a turn without one would otherwise read the file as the bot.
        Assert.True(FilesCredential.IsAgenticUserTurn(Recipient(agenticUserId: "agentic-user-1")));
    }

    [Fact]
    public void IsAnAgenticUserTurn_WhenBothSaySo()
        => Assert.True(FilesCredential.IsAgenticUserTurn(Recipient(agenticUserId: "agentic-user-1", role: "agenticUser")));

    [Theory]
    [InlineData(null, null)] // neither
    [InlineData(null, "agenticAppInstance")] // an agentic app instance acting as itself
    [InlineData("", null)] // an empty agentic user ID
    [InlineData("", "user")]
    public void IsNotAnAgenticUserTurn_WithoutAnAgenticUserIdOrRole(string? agenticUserId, string? role)
        => Assert.False(FilesCredential.IsAgenticUserTurn(Recipient(agenticUserId, role)));

    [Fact]
    public void IsNotAnAgenticUserTurn_WithoutARecipient_OrWhenTheRoleIsNotAString()
    {
        ChannelAccount numericRole = JsonSerializer.Deserialize<ChannelAccount>("""{"id":"bot-1","role":1}""")!;

        Assert.False(FilesCredential.IsAgenticUserTurn(null));
        Assert.False(FilesCredential.IsAgenticUserTurn(numericRole));
    }

    // ==================== Select on an agentic user's turn without the IDs ====================

    public static TheoryData<AgenticIdentity?, string> IncompleteAgenticUsers => new()
    {
        { null, "no agentic app ID and agentic user ID," }, // the role alone marked the turn
        { new AgenticIdentity { AgenticAppBlueprintId = "blueprint-1" }, "no agentic app ID and agentic user ID," },
        { new AgenticIdentity { AgenticUserId = "agentic-user-1" }, "no agentic app ID," },
        { new AgenticIdentity { AgenticAppId = "agentic-app-1" }, "no agentic user ID," },
        { new AgenticIdentity { AgenticAppId = "", AgenticUserId = "agentic-user-1" }, "no agentic app ID," },
    };

    [Theory]
    [MemberData(nameof(IncompleteAgenticUsers))]
    public async Task ReadsAsTheAgenticUserWithNoToken_WhenAnAgenticUsersTurnLacksAnId(AgenticIdentity? identity, string missing)
    {
        // A null credential would read the file as the bot. The agentic user's
        // credential keeps it on the Graph route, where the failing token surfaces before any request is made.
        bool agenticTokenRequested = false;

        GraphCredential? credential = FilesCredential.Select(
            identity,
            agenticUserTurn: true,
            graphBaseUrlRoot: null,
            getAgenticGraphToken: (_, _) =>
            {
                agenticTokenRequested = true;
                return Token("agentic-token");
            });

        Assert.NotNull(credential);
        Assert.Equal(FileActor.AgenticUser, credential.Actor);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => credential.GetTokenAsync());

        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
        Assert.Contains("so no token was requested", error.Message, StringComparison.Ordinal);
        Assert.False(agenticTokenRequested);
    }

    // ==================== SelectSharePoint ====================

    private const string SharePointScope = "https://contoso.sharepoint.com/.default";

    private static Task<string?> Kind(string? kind) => Task.FromResult(kind);

    private static readonly ChannelAccount Bot = new() { Id = "bot-1" };

    /// <summary><see cref="FilesCredential.SelectSharePoint"/>, failing the test if the agentic app instance's token is asked for unless <paramref name="agentic"/> is given.</summary>
    private static SharePointCredential? SharePoint(
        string? channelId,
        ChannelAccount? recipient,
        string? tenantId,
        Func<string, string?, CancellationToken, Task<string?>> bot,
        Func<Task<string?>> kind,
        Func<string, string, string?, CancellationToken, Task<string?>>? agentic = null)
        => FilesCredential.SelectSharePoint(channelId, recipient, tenantId, bot, kind, agentic ?? ((_, _, _, _) => throw new InvalidOperationException("the agentic app instance's token was asked for")));

    private static ChannelAccount AgenticAppInstance(string? agenticAppId, string? role = null)
    {
        ChannelAccount recipient = new() { Id = "bot-1", AgenticAppId = agenticAppId, AgenticAppBlueprintId = "blueprint-1" };

        if (role is not null)
        {
            recipient.Properties["role"] = role;
        }

        return recipient;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("agenticAppInstance")]
    public async Task SharePoint_SendsTheAgenticAppInstancesOwnToken_NeverTheBots(string? role)
    {
        List<(string Scope, string AgenticAppId, string? TenantId)> calls = [];
        bool appTokenRequested = false;
        bool kindRequested = false;

        SharePointCredential? credential = SharePoint("msteams", AgenticAppInstance("agentic-app-1", role), "tenant-42", (_, _, _) =>
        {
            appTokenRequested = true;
            return Token("bot-token");
        }, () =>
        {
            kindRequested = true;
            return Kind("certificate");
        }, (scope, agenticAppId, tenantId, _) =>
        {
            calls.Add((scope, agenticAppId, tenantId));
            return Token("agent-instance-token");
        });

        Assert.NotNull(credential);
        Assert.Equal("tenant-42", credential.ConversationTenantId);
        Assert.Empty(calls);
        Assert.Equal("agent-instance-token", await credential.GetTokenAsync(SharePointScope, "file-tenant"));
        Assert.Equal((SharePointScope, "agentic-app-1", "file-tenant"), Assert.Single(calls));
        Assert.Equal("agentic_app", await credential.GetKindAsync());
        Assert.False(appTokenRequested);
        Assert.False(kindRequested);
    }

    public static TheoryData<ChannelAccount> AgenticRecipientsWithNoSharePointToken => new()
    {
        AgenticAppInstance(null, "agenticAppInstance"), // the role alone marks an agentic app instance, but there's no app ID to get its token with
        AgenticAppInstance("", "AGENTICAPPINSTANCE"),
        AgenticAppInstance(null), // a blueprint alone
    };

    [Theory]
    [MemberData(nameof(AgenticRecipientsWithNoSharePointToken))]
    public void SharePoint_BuildsNone_ForAnAgenticRecipientWithNoAgenticAppId(ChannelAccount recipient)
    {
        bool appTokenRequested = false;

        SharePointCredential? credential = SharePoint("msteams", recipient, "tenant-1", (_, _, _) =>
        {
            appTokenRequested = true;
            return Token("bot-token");
        }, () => Kind("certificate"));

        Assert.Null(credential);
        Assert.False(appTokenRequested);
    }

    [Fact]
    public void SharePoint_BuildsNone_ForAnAgenticAppInstanceOffTeams()
        => Assert.Null(SharePoint("webchat", AgenticAppInstance("agentic-app-1", "agenticAppInstance"), "tenant-1", (_, _, _) => Token("bot-token"), () => Kind("certificate"), (_, _, _, _) => Token("agent-instance-token")));

    [Theory]
    [InlineData("agentic-app-1", null, true)]
    [InlineData(null, "agenticAppInstance", true)]
    [InlineData(null, "AgenticAppInstance", true)]
    [InlineData("agentic-app-1", "agenticUser", false)] // an agentic user's turn
    [InlineData(null, null, false)]
    [InlineData("", "user", false)]
    public void IsAnAgenticAppInstanceTurn_WhenTheAppIdOrTheRoleSaysSo_AndItIsNotAnAgenticUsersTurn(string? agenticAppId, string? role, bool expected)
        => Assert.Equal(expected, FilesCredential.IsAgenticAppInstanceTurn(AgenticAppInstance(agenticAppId, role)));

    [Fact]
    public void SharePoint_BuildsNone_ForAnAgenticUsersTurn()
    {
        // An agentic user's turn isn't sent the bot's token: its files are read through Graph with the agentic user's token.
        bool appTokenRequested = false;
        bool kindRequested = false;

        SharePointCredential? credential = SharePoint("msteams", Recipient(agenticUserId: "agentic-user-1"), "tenant-1", (_, _, _) =>
        {
            appTokenRequested = true;
            return Token("sp-token");
        }, () =>
        {
            kindRequested = true;
            return Kind("certificate");
        });

        Assert.Null(credential);
        Assert.False(appTokenRequested);
        Assert.False(kindRequested);
    }

    [Fact]
    public void SharePoint_BuildsNone_ForAnAgenticUsersTurnWithNoAgenticIds()
    {
        // The role alone marks the turn. The bot's own token must still not read the file.
        bool appTokenRequested = false;
        bool kindRequested = false;

        SharePointCredential? credential = SharePoint("msteams", new ChannelAccount { Id = "bot-1", Properties = { ["role"] = "agenticUser" } }, "tenant-1", (_, _, _) =>
        {
            appTokenRequested = true;
            return Token("sp-token");
        }, () =>
        {
            kindRequested = true;
            return Kind("certificate");
        });

        Assert.Null(credential);
        Assert.False(appTokenRequested);
        Assert.False(kindRequested);
    }

    [Theory]
    [InlineData("webchat")]
    [InlineData("directline")]
    [InlineData("msteamsx")]
    [InlineData("")]
    [InlineData(null)]
    public void SharePoint_BuildsNone_OffTeams_BecauseTheSenderControlsTheAttachment(string? channelId)
    {
        bool appTokenRequested = false;

        SharePointCredential? credential = SharePoint(channelId, Bot, "tenant-1", (_, _, _) =>
        {
            appTokenRequested = true;
            return Token("sp-token");
        }, () => Kind("certificate"));

        Assert.Null(credential);
        Assert.False(appTokenRequested);
    }

    [Fact]
    public void SharePoint_BuildsOne_OnATeamsSubChannel()
    {
        SharePointCredential? credential = SharePoint("msteams:COPILOT", Bot, "tenant-1", (_, _, _) => Token("sp-token"), () => Kind("certificate"));

        Assert.NotNull(credential);
    }

    [Fact]
    public async Task SharePoint_CarriesTheConversationTenant_AndAcquiresTheAppTokenOnlyWhenAsked()
    {
        List<(string Scope, string? TenantId)> calls = [];
        int kindCalls = 0;

        SharePointCredential? credential = SharePoint("msteams", Bot, "tenant-42", (scope, tenantId, _) =>
        {
            calls.Add((scope, tenantId));
            return Token("sp-token");
        }, () =>
        {
            kindCalls++;
            return Kind("certificate");
        });

        Assert.NotNull(credential);
        Assert.Equal("tenant-42", credential.ConversationTenantId);
        Assert.Empty(calls);
        Assert.Equal(0, kindCalls);
        Assert.Equal("sp-token", await credential.GetTokenAsync(SharePointScope, "file-tenant"));
        (string scope, string? tenantId) = Assert.Single(calls);
        Assert.Equal(SharePointScope, scope);
        Assert.Equal("file-tenant", tenantId);
        Assert.Equal("certificate", await credential.GetKindAsync());
        Assert.Equal(1, kindCalls);
    }

    [Fact]
    public async Task SharePoint_ReportsNoToken_WhenTheAppHasNoCredentials()
    {
        SharePointCredential? credential = SharePoint("msteams", Bot, null, (_, _, _) => Token(null), () => Kind("none"));

        Assert.NotNull(credential);
        Assert.Null(await credential.GetTokenAsync(SharePointScope, "tenant-1"));
        Assert.Equal("none", await credential.GetKindAsync());
    }

    [Fact]
    public async Task SharePoint_KindIsUnknown_ForACredentialBuiltWithThePublicConstructor()
    {
        SharePointCredential credential = new((_, _, _) => Token("sp-token"), "tenant-1");

        Assert.Null(await credential.GetKindAsync());
    }

    [Fact]
    public void SharePoint_NeedsTheTokenFunction_AndTheKindFunction()
    {
        Assert.Throws<ArgumentNullException>("token", () => new SharePointCredential(null!, "tenant-1"));
        Assert.Throws<ArgumentNullException>("kind", () => new SharePointCredential((_, _, _) => Token("sp-token"), "tenant-1", null!));
    }

    // ==================== SelectInlineImage ====================

    private static readonly AgenticIdentity AgenticUser = new()
    {
        AgenticAppBlueprintId = "blueprint-1",
        AgenticAppId = "agentic-app-1",
        AgenticUserId = "31e29ddb-e4ce-427e-8bda-1a37eb12d43f",
        TenantId = "tenant-1",
    };

    private static BotApiCredential InlineImage(Func<Task<string?>> token, AgenticIdentity? agenticIdentity = null, Uri? serviceUrl = null)
        => FilesCredential.SelectInlineImage(agenticIdentity, serviceUrl, (_, _) => token());

    [Fact]
    public void InlineImage_ReadsAsTheApp_WhenThereIsNoAgenticIdentity_AndAsTheAgenticUser_WhenThereIs()
    {
        Assert.Equal(FileActor.App, InlineImage(() => Token("bot-token")).Actor);
        Assert.Equal(FileActor.AgenticUser, InlineImage(() => Token("bot-token"), AgenticUser).Actor);
    }

    [Theory]
    [InlineData(null, "31e29ddb-e4ce-427e-8bda-1a37eb12d43f")]
    [InlineData("agentic-app-1", null)]
    public void InlineImage_ReadsAsTheApp_WhenTheAgenticIdentityCannotBackAnAgenticToken(string? agenticAppId, string? agenticUserId)
    {
        // The turn's API client sends an app token for these, so that is the identity a refusal names.
        AgenticIdentity identity = new() { AgenticAppBlueprintId = "blueprint-1", AgenticAppId = agenticAppId, AgenticUserId = agenticUserId };

        Assert.Equal(FileActor.App, InlineImage(() => Token("bot-token"), identity).Actor);
    }

    [Fact]
    public void InlineImage_ReadsAsTheAgenticUser_WhenTheAgenticUserIdIsNotAGuid()
    {
        // The turn's API client refuses to send any token for this identity, so the inline image is never read as the app.
        AgenticIdentity identity = new() { AgenticAppBlueprintId = "blueprint-1", AgenticAppId = "agentic-app-1", AgenticUserId = "agentic-user-1" };

        Assert.Equal(FileActor.AgenticUser, InlineImage(() => Token("bot-token"), identity).Actor);
    }

    [Fact]
    public async Task InlineImage_HandsTheAgenticIdentityToTheTokenSource()
    {
        AgenticIdentity? seen = null;
        BotApiCredential credential = FilesCredential.SelectInlineImage(AgenticUser, null, (identity, _) =>
        {
            seen = identity;
            return Token("bot-token");
        });

        await credential.GetTokenAsync();

        Assert.Same(AgenticUser, seen);
    }

    [Fact]
    public async Task InlineImage_ResolvesTheToken()
    {
        Assert.Equal("plain", await InlineImage(() => Token("plain")).GetTokenAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task InlineImage_ReportsNoToken_ForAnAbsentOrBlankSource(string? token)
    {
        Assert.Null(await InlineImage(() => Token(token)).GetTokenAsync());
    }

    [Fact]
    public void InlineImage_CarriesTheServiceUrlItWasGivenAsTheAllowedDestination()
    {
        BotApiCredential credential = InlineImage(() => Token("bot-token"), serviceUrl: new Uri("https://smba.trafficmanager.net/amer/"));

        Assert.Equal(new Uri("https://smba.trafficmanager.net/amer/"), credential.ServiceUrl);
    }

    [Fact]
    public async Task InlineImage_ReadsTheTokenSourceAtFetchTime_RatherThanWhenBuilt()
    {
        string current = "first";
        BotApiCredential credential = InlineImage(() => Token(current));

        current = "second";

        Assert.Equal("second", await credential.GetTokenAsync());
    }
}
