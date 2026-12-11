// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Text.Json.Nodes;

using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Http;
using Microsoft.Teams.Core.Schema;
using Xunit.Abstractions;

namespace IntegrationTests;

/// <summary>
/// Integration tests for replying inside a reply chain against the live service.
/// </summary>
/// <remarks>
/// These exercise <see cref="ConversationClient.SendReplyChainActivityAsync"/>, which posts to <c>/v3/conversations/{conversationId}/replyChains/{rootId}</c>, directly and through <see cref="Microsoft.Teams.Apps.Clients.ConversationApiClient.CreateReplyChainActivityAsync"/> and <see cref="Microsoft.Teams.Apps.Clients.ConversationApiClient.CreateTargetedReplyChainActivityAsync"/>, the methods <c>Context</c> uses to place a message in a reply chain.
/// Besides plain replies, they send requests <c>Context</c> makes on this route: a reply that quotes its root, a typing activity, a targeted reply, and a reply under a deleted root, plain and quoting it.
/// <c>Context.ReplyAsync</c> applies the reply mode before it sends, so these tests do not set one: they send what each mode produces, a quoted reply for the default <see cref="ReplyMode.Combined"/> mode and a plain one for <see cref="ReplyMode.Thread"/> mode, and in a chat <see cref="ReplyMode.Quote"/> mode uses this route only inside a thread.
/// The conversation id is the id of the chat or channel, never the inbound conversation id.
/// The service returns a distinct, editable activity whether or not the reply lands in the chain, so these tests do not observe reply-chain membership.
/// A bot has no operation that reads a conversation back, so membership is observable only in the Teams client.
/// What the service does enforce is checked directly: it rejects a conversation id that carries a suffix and a root that is itself a reply.
/// Streaming cases exercise complete service request sequences with SDK-built payloads, not the writer's factory or route selection.
/// Their post-final edit verifies addressability and replaces the final content, so its edited rendering is not final-card placement evidence.
/// Run them with the canary service url, because the route is not deployed on every ring.
/// With an agentic user configured, every test runs as that user, so the user must be a member of the test channel's team as well as in a personal chat with the test user.
/// </remarks>
public class ThreadingTests : IClassFixture<IntegrationTestFixture>
{
    private readonly IntegrationTestFixture _f;
    private readonly ITestOutputHelper _output;

    public ThreadingTests(IntegrationTestFixture fixture, ITestOutputHelper output)
    {
        _f = fixture;
        _f.OutputHelper = output;
        _output = output;
    }

    private static CoreActivityInput Message(string text) =>
        CoreActivityInput.CreateBuilder()
            .WithType(ActivityType.Message)
            .WithProperty("text", text)
            .Build();

    private BotRequestContext? Context => BotRequestContext.FromAgenticIdentity(_f.AgenticIdentity);

    /// <summary>
    /// Posts a root message and returns its activity id, so each test replies under a root it owns
    /// rather than one left behind by an earlier run.
    /// </summary>
    private async Task<string> CreateRootAsync(string conversationId, string label)
    {
        SendActivityResponse? root = await _f.ConversationClient.SendActivityAsync(
            conversationId,
            Message($"[Threading] {label} root at `{DateTime.UtcNow:s}`"),
            _f.ServiceUrl,
            requestContext: Context);

        Assert.NotNull(root?.Id);
        return root.Id;
    }

    /// <summary>
    /// Replies beneath a root and asserts the service created a distinct, addressable activity.
    /// </summary>
    /// <remarks>
    /// A 2xx alone is weak evidence here, because a reply that is posted flat also returns 2xx.
    /// Updating the reply afterwards proves a real activity came back.
    /// </remarks>
    private async Task<string> ReplyAndVerifyAsync(string conversationId, string rootId, string label)
    {
        SendActivityResponse? reply = await _f.ConversationClient.SendReplyChainActivityAsync(
            conversationId,
            rootId,
            Message($"[Threading] {label} reply at `{DateTime.UtcNow:s}`"),
            _f.ServiceUrl,
            requestContext: Context);

        return await VerifyEditableAsync(conversationId, rootId, reply, label);
    }

    /// <summary>
    /// Asserts a reply is a distinct activity from its root, then updates it.
    /// </summary>
    private async Task<string> VerifyEditableAsync(string conversationId, string rootId, SendActivityResponse? reply, string label)
    {
        Assert.NotNull(reply?.Id);
        Assert.NotEqual(rootId, reply.Id);
        _output.WriteLine($"{label}: root {rootId} -> reply {reply.Id}");

        UpdateActivityResponse updated = await _f.ConversationClient.UpdateActivityAsync(
            conversationId,
            reply.Id,
            Message($"[Threading] {label} reply edited at `{DateTime.UtcNow:s}`"),
            _f.ServiceUrl,
            false,
            Context);

        Assert.Equal(reply.Id, updated.Id);
        return reply.Id;
    }

    /// <summary>
    /// Resolves the conversation a scope names, skipping the test when the environment cannot supply it.
    /// </summary>
    private string ConversationFor(string scope)
    {
        if (scope == "personal")
        {
            Skip.If(string.IsNullOrWhiteSpace(_f.PersonalConversationId), "TEST_PERSONALCONVERSATIONID is not set");
            return _f.PersonalConversationId!;
        }

        if (scope == "group")
        {
            Skip.If(string.IsNullOrWhiteSpace(_f.GroupConversationId), "TEST_GROUPCONVERSATIONID is not set");
            return _f.GroupConversationId!;
        }

        return _f.ChannelId;
    }

    private async Task<HttpRequestException> ReplyExpectingFailureAsync(string conversationId, string rootId, string label)
    {
        return await Assert.ThrowsAsync<HttpRequestException>(() => _f.ConversationClient.SendReplyChainActivityAsync(
            conversationId,
            rootId,
            Message($"[Threading] {label} at `{DateTime.UtcNow:s}`"),
            _f.ServiceUrl,
            requestContext: Context));
    }

    [SkippableTheory(Timeout = 45000)]
    [Trait("Category", "Threading")]
    [InlineData("personal", true, true)]
    [InlineData("personal", false, true)]
    [InlineData("group", true, true)]
    [InlineData("group", false, true)]
    [InlineData("channel", true, true)]
    [InlineData("personal", false, false)]
    public async Task StreamSequence_RetainsServerIdThroughFinalCard(string scope, bool informativeFirst, bool placed)
    {
        string conversationId = ConversationFor(scope);
        string label = $"IT-net-{scope}-{(placed ? "reply-chain" : "activities")}-{(informativeFirst ? "informative-first" : "content-first")}";
        string rootId = await CreateRootAsync(conversationId, label);

        string activityConversationId = scope == "channel" ? $"{conversationId};messageid={rootId}" : conversationId;
        int sequence = 1;
        StreamingActivityInput first = StreamingActivityInput.CreateBuilder()
            .WithText($"[Threading] {label}: {(informativeFirst ? "Preparing an answer." : "Answer ")}")
            .WithStreamInfo(informativeFirst ? StreamTypes.Informative : StreamTypes.Streaming, streamSequence: sequence)
            .Build();
        first.ReplyToId = rootId;
        SendActivityResponse? started = await SendAsync(first, firstRequest: true);
        Assert.False(string.IsNullOrWhiteSpace(started?.Id));
        string streamId = started!.Id!;
        Assert.NotEqual(rootId, streamId);
        _output.WriteLine($"{label}: root {rootId}, stream {streamId}");

        foreach (string text in new[] { "Answer part 1.", "Answer part 1. Part 2." })
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            StreamingActivityInput chunk = StreamingActivityInput.CreateBuilder()
                .WithText($"[Threading] {label}: {text}")
                .WithStreamInfo(StreamTypes.Streaming, streamId, ++sequence)
                .Build();
            chunk.ReplyToId = rootId;
            SendActivityResponse? acknowledgement = await SendAsync(chunk, firstRequest: false);
            _output.WriteLine($"{label}: sequence {sequence}, retained stream {streamId}, response id {acknowledgement?.Id ?? "(empty)"}");
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
        MessageActivityInput final = new MessageActivityInput()
            .WithText($"[Threading] {label}: Answer part 1. Part 2.")
            .AddAttachment(new TeamsAttachment
            {
                ContentType = AttachmentContentType.AdaptiveCard,
                Content = new JsonObject
                {
                    ["type"] = "AdaptiveCard",
                    ["version"] = "1.5",
                    ["body"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "TextBlock",
                        ["text"] = $"[Threading] {label} final card",
                        ["wrap"] = true
                    })
                }
            })
            .AddEntity(new StreamInfoEntity { StreamType = StreamTypes.Final, StreamId = streamId });
        final.ReplyToId = rootId;
        SendActivityResponse? finalized = await SendAsync(final, firstRequest: false);
        _output.WriteLine($"{label}: final accepted for stream {streamId}, response id {finalized?.Id ?? "(empty)"}");
        if (!string.IsNullOrEmpty(finalized?.Id))
        {
            Assert.Equal(streamId, finalized.Id);
        }

        _output.WriteLine($"{label}: replacing stream {streamId} content/card with a post-final addressability edit; not final-card UI evidence.");
        UpdateActivityResponse updated = await _f.ConversationClient.UpdateActivityAsync(
            activityConversationId,
            streamId,
            Message($"[Threading] {label}: post-final addressability edit at `{DateTime.UtcNow:s}`"),
            _f.ServiceUrl,
            requestContext: Context);
        Assert.Equal(streamId, updated.Id);

        Task<SendActivityResponse?> SendAsync(TeamsActivityInput activity, bool firstRequest)
        {
            bool useReplyChain = placed && (scope != "channel" || firstRequest);
            _output.WriteLine($"{label}: POST {(useReplyChain ? "replyChains" : "activities")}, stream retained as {activity.Entities?.OfType<StreamInfoEntity>().Single().StreamId ?? "(new)"}");
            return useReplyChain
                ? _f.ConversationClient.SendReplyChainActivityAsync(conversationId, rootId, activity, _f.ServiceUrl, requestContext: Context)
                : _f.ConversationClient.SendActivityAsync(activityConversationId, activity, _f.ServiceUrl, requestContext: Context);
        }
    }

    [SkippableTheory(Timeout = 15000)]
    [Trait("Category", "Threading")]
    [InlineData("personal")]
    [InlineData("channel")]
    public async Task SendReplyChainActivity_CreatesEditableReply(string scope)
    {
        string conversationId = ConversationFor(scope);

        string rootId = await CreateRootAsync(conversationId, scope);
        await ReplyAndVerifyAsync(conversationId, rootId, scope);
    }

    [SkippableTheory(Timeout = 15000)]
    [Trait("Category", "Threading")]
    [InlineData("personal")]
    [InlineData("channel")]
    public async Task SendReplyChainActivity_WithAConversationIdThatCarriesASuffix_IsRejected(string scope)
    {
        string conversationId = ConversationFor(scope);
        string rootId = await CreateRootAsync(conversationId, scope);

        HttpRequestException error = await ReplyExpectingFailureAsync($"{conversationId};messageid={rootId}", rootId, $"{scope} suffixed id");

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [SkippableTheory(Timeout = 20000)]
    [Trait("Category", "Threading")]
    [InlineData("personal")]
    [InlineData("channel")]
    public async Task SendReplyChainActivity_WithAReplyAsTheRoot_IsRejected(string scope)
    {
        string conversationId = ConversationFor(scope);
        string rootId = await CreateRootAsync(conversationId, scope);
        string replyId = await ReplyAndVerifyAsync(conversationId, rootId, scope);

        HttpRequestException error = await ReplyExpectingFailureAsync(conversationId, replyId, $"{scope} reply as root");

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [SkippableTheory(Timeout = 15000)]
    [Trait("Category", "Threading")]
    [InlineData("personal")]
    [InlineData("channel")]
    public async Task CreateReplyChainActivity_QuotingTheRoot_CreatesEditableReply(string scope)
    {
        string conversationId = ConversationFor(scope);
        string rootId = await CreateRootAsync(conversationId, $"{scope} quoted");

        SendActivityResponse? reply = await _f.ScopedApiClient.Conversations.CreateReplyChainActivityAsync(
            conversationId,
            rootId,
            new MessageActivityInput()
                .WithText($"[Threading] {scope} quoted reply at `{DateTime.UtcNow:s}`")
                .PrependQuote(rootId));

        await VerifyEditableAsync(conversationId, rootId, reply, $"{scope} quoted");
    }

    [SkippableTheory(Timeout = 20000)]
    [Trait("Category", "Threading")]
    [InlineData("personal")]
    [InlineData("channel")]
    public async Task CreateReplyChainActivity_WithATypingActivity_IsAccepted(string scope)
    {
        string conversationId = ConversationFor(scope);
        string rootId = await CreateRootAsync(conversationId, $"{scope} typing");
        await ReplyAndVerifyAsync(conversationId, rootId, $"{scope} typing");

        // Context.TypingAsync sends a TeamsActivityInput of type typing, whose constructor is internal.
        // This input serializes to the same body, {"type":"typing"}.
        // The service answers 202 with no id, so the test checks only that the request is accepted.
        await _f.ScopedApiClient.Conversations.CreateReplyChainActivityAsync(
            conversationId,
            rootId,
            new MessageActivityInput { Type = TeamsActivityTypes.Typing });
    }

    /// <summary>
    /// A personal chat rejects targeted messages, so this runs in the channel only.
    /// </summary>
    [SkippableFact(Timeout = 15000)]
    [Trait("Category", "Threading")]
    public async Task CreateTargetedReplyChainActivity_InAChannel_CreatesReply()
    {
        Skip.If(_f.AgenticIdentity is not null, "Targeted activities return 500 with agentic identity, a service limitation");

        string rootId = await CreateRootAsync(_f.ChannelId, "channel targeted");
        // The service rejects a targeted message from a bot to an agentic user ("Bot to Agent targeted messages are not allowed.").
        // The recipient is therefore the test user, TEST_USER_ID, rather than the first roster member, which can be an agent.
        MessageActivityInput activity = new MessageActivityInput()
            .WithText($"[Threading] channel targeted reply at `{DateTime.UtcNow:s}`")
            .WithRecipient(TeamsChannelAccount.FromChannelAccount(new ChannelAccount { Id = _f.UserId })!, isTargeted: true);

        SendActivityResponse? reply = await _f.ScopedApiClient.Conversations.CreateTargetedReplyChainActivityAsync(_f.ChannelId, rootId, activity);

        Assert.NotNull(reply?.Id);
        Assert.NotEqual(rootId, reply.Id);
        _output.WriteLine($"channel targeted: root {rootId} -> reply {reply.Id}");
    }

    [SkippableTheory(Timeout = 20000)]
    [Trait("Category", "Threading")]
    [InlineData("personal")]
    [InlineData("channel")]
    public async Task SendReplyChainActivity_UnderADeletedRoot_CreatesEditableReply(string scope)
    {
        string conversationId = ConversationFor(scope);
        string rootId = await CreateRootAsync(conversationId, $"{scope} deleted");
        await _f.ConversationClient.DeleteActivityAsync(conversationId, rootId, _f.ServiceUrl, requestContext: Context);

        await ReplyAndVerifyAsync(conversationId, rootId, $"{scope} deleted root");
    }

    /// <summary>
    /// In a chat, the default <see cref="ReplyMode.Combined"/> reply to a deleted top-level message quotes the deleted message under it.
    /// In a channel a reply to a delete is not placed in a reply chain, so this runs in the personal chat only.
    /// </summary>
    [SkippableFact(Timeout = 20000)]
    [Trait("Category", "Threading")]
    public async Task CreateReplyChainActivity_QuotingADeletedRoot_CreatesEditableReply()
    {
        string conversationId = ConversationFor("personal");
        string rootId = await CreateRootAsync(conversationId, "personal deleted quoted");
        await _f.ConversationClient.DeleteActivityAsync(conversationId, rootId, _f.ServiceUrl, requestContext: Context);

        SendActivityResponse? reply = await _f.ScopedApiClient.Conversations.CreateReplyChainActivityAsync(
            conversationId,
            rootId,
            new MessageActivityInput()
                .WithText($"[Threading] personal deleted quoted reply at `{DateTime.UtcNow:s}`")
                .PrependQuote(rootId));

        await VerifyEditableAsync(conversationId, rootId, reply, "personal deleted quoted");
    }
}
