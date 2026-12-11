// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Teams.Apps.Clients;
using Microsoft.Teams.Apps.MessageExtensions;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Apps.TaskModules;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Http;
using Microsoft.Teams.Core.Schema;
using Moq;

namespace Microsoft.Teams.Apps.UnitTests;

public class ContextReplyChainPlacementTests
{
    private const string ChatId = "19:user_bot@thread.v2";
    private const string ChannelId = "19:channel@thread.tacv2";
    private const string ChannelThreadConversationId = ChannelId + ";messageid=root-1";
    private const string GroupChatId = "19:group@thread.v2";
    private const string OpaqueConversationId = "a:opaque-inbound-conversation";

    [Fact]
    public async Task Send_InboundInsideReplyChain_RepliesInThatChainUsingPayloadIds()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } }));

        await context.SendAsync("hi");

        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.False(harness.Reply.IsTargeted);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_InboundTopLevelMessage_SendsToInboundConversation()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "root-1",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } }));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("{ \"chat\": { \"id\": \"" + ChatId + "\" } }")]
    [InlineData("{ \"replyChain\": { \"id\": \"root-1\" } }")]
    [InlineData("{ \"chat\": { \"id\": \"" + ChatId + "\" }, \"replyChain\": {} }")]
    [InlineData("{ \"chat\": {}, \"replyChain\": { \"id\": \"root-1\" } }")]
    [InlineData("{ \"chat\": { \"id\": \" \" }, \"replyChain\": { \"id\": \"root-1\" } }")]
    [InlineData("{ \"chat\": { \"id\": \"" + ChatId + "\" }, \"replyChain\": { \"id\": \" \" } }")]
    [InlineData("{}")]
    public async Task Send_PayloadMissingAnId_SendsToInboundConversation(string channelDataJson)
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: JsonDocument.Parse(channelDataJson).RootElement));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_ChannelReplyWithoutReplyChain_SendsToInboundConversationUnchanged()
    {
        Harness harness = CreateHarness();
        string inboundConversationId = $"{ChannelId};messageid=root-1";
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: inboundConversationId,
            id: "reply-2",
            channelData: new { channel = new { id = ChannelId } },
            conversationType: "channel"));

        await context.SendAsync("hi");

        Assert.Equal(inboundConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_ChannelWithWhitespaceChannelId_SendsToInboundConversationUnchanged()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: ChannelThreadConversationId,
            id: "reply-2",
            channelData: new { channel = new { id = " " }, replyChain = new { id = "root-1" } },
            conversationType: "channel"));

        await context.SendAsync("hi");

        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_ChannelRootPost_RepliesInTheReplyChainOfThePost()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: $"{ChannelId};messageid=root-1",
            id: "root-1",
            channelData: new { channel = new { id = ChannelId }, replyChain = new { id = "root-1" } },
            conversationType: "channel"));

        await context.SendAsync("hi");

        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_ChannelThreadReply_RepliesInTheReplyChainOfTheThread()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        await context.SendAsync("hi");

        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_ChannelThreadReplyWithReplyChainButNoChannelId_SendsToInboundConversationUnchanged()
    {
        Harness harness = CreateHarness();
        string inboundConversationId = $"{ChannelId};messageid=root-1";
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: inboundConversationId,
            id: "reply-2",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } },
            conversationType: "channel"));

        await context.SendAsync("hi");

        Assert.Equal(inboundConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("personal", OpaqueConversationId, ChatId)]
    [InlineData("groupChat", GroupChatId, GroupChatId)]
    public async Task Typing_InboundInsideReplyChain_RepliesInThatChain(string conversationType, string conversationId, string chatId)
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: conversationId,
            id: "105",
            channelData: new { chat = new { id = chatId }, replyChain = new { id = "100" } },
            conversationType: conversationType));

        await context.TypingAsync();

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(chatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(TeamsActivityTypes.Typing, harness.Reply.Activity!.Type);
        Assert.False(harness.Reply.IsTargeted);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData("top-level")]
    [InlineData("without-reply-chain")]
    [InlineData("conversation-update")]
    public async Task Typing_InboundNotInsideAThread_SendsToInboundConversation(string inbound)
    {
        Harness harness = CreateHarness();
        TeamsActivity activity = inbound switch
        {
            "top-level" => Inbound(
                conversationId: OpaqueConversationId,
                id: "100",
                channelData: new { chat = new { id = ChatId }, replyChain = new { id = "100" } },
                conversationType: "personal"),
            "without-reply-chain" => Inbound(
                conversationId: OpaqueConversationId,
                id: "105",
                channelData: new { chat = new { id = ChatId } },
                conversationType: "personal"),
            _ => Shape("other", messageId: "105", replyChainId: "100", type: "conversationUpdate"),
        };
        Context<TeamsActivity> context = new(harness.App, activity);

        await context.TypingAsync();

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(TeamsActivityTypes.Typing, harness.Send.Activity!.Type);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Typing_PersonalReplyChainRouteRejected_PropagatesWithoutSendingToTheInboundConversation(HttpStatusCode statusCode)
    {
        Harness harness = CreateHarness(statusCode);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "105",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "100" } },
            conversationType: "personal"));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.TypingAsync());

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Typing_ChannelReplyChainRouteNotFound_SendsToInboundConversationInstead()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        await context.TypingAsync();

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.Equal(TeamsActivityTypes.Typing, harness.Send.Activity!.Type);
    }

#pragma warning disable CS0618 // exercising the obsolete Typing overload
    [Fact]
    public async Task ObsoleteTyping_InboundInsideReplyChain_RepliesInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "105",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "100" } },
            conversationType: "personal"));

        await context.Typing();

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(TeamsActivityTypes.Typing, harness.Reply.Activity!.Type);
        Assert.False(harness.Reply.IsTargeted);
        Assert.Equal(0, harness.Send.Calls);
    }
#pragma warning restore CS0618

    [Theory]
    [InlineData("card-message")]
    [InlineData("card-invoke")]
    [InlineData("message-action")]
    [InlineData("reaction")]
    [InlineData("edit")]
    [InlineData("delete")]
    public async Task Send_ShapeOnAMessageInsideAThread_RepliesInThatChain(string shape)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId: "105", replyChainId: "100"));

        await context.SendAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData("typed-message")]
    [InlineData("card-message")]
    [InlineData("card-invoke")]
    [InlineData("message-action")]
    [InlineData("reaction")]
    [InlineData("edit")]
    [InlineData("delete")]
    public async Task Send_ShapeOnATopLevelMessage_SendsToInboundConversation(string shape)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId: "100", replyChainId: "100"));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_ReactionWithoutAReplyToId_IsNotPlacedAndDoesNotUseItsOwnId()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("reaction", messageId: "105", replyChainId: "100", replyToId: ""));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_ReactionWhoseIdDiffersFromItsReplyToId_IsPlacedByTheReplyToId()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("reaction", messageId: "100", replyChainId: "100", replyToId: "105"));

        await context.SendAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_MessageActionInsideAThread_ComparesTheMessagePayloadIdNotTheReplyId()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("message-action", messageId: "105", replyChainId: "100", replyToId: "100"));

        await context.SendAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal("100", harness.Reply.ActivityId);
    }

    [Theory]
    [InlineData("card-message", "1:abc")]
    [InlineData("card-message", "0")]
    [InlineData("card-message", "000")]
    [InlineData("card-message", "12a")]
    [InlineData("card-invoke", "1:abc")]
    [InlineData("card-invoke", "0")]
    [InlineData("card-invoke", "000")]
    [InlineData("card-invoke", "12a")]
    [InlineData("card-message", "")]
    [InlineData("card-invoke", "")]
    [InlineData("card-message", "١٠٥")]
    [InlineData("card-invoke", "١٠٥")]
    public async Task Send_CardShapeWithAReplyToIdThatIsNotAPlainNumber_SendsToInboundConversation(string shape, string replyToId)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId: replyToId, replyChainId: "100"));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_CardMessageWithoutAReplyToId_SendsToInboundConversation()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("card-message", messageId: null, replyChainId: "100"));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Send_InvokeNotTiedToAMessageWithAReplyChainId_RepliesInThatChain()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("contextless-invoke", messageId: null, replyChainId: "100"));

        await context.SendAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
    }

    [Fact]
    public async Task Send_InvokeNotTiedToAMessageWithoutAReplyChainId_SendsToInboundConversation()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("contextless-invoke", messageId: null, replyChainId: null));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    // Rows: shape, message id, reply chain id, replyToId, channelData.source as JSON (null means omitted), expected to be placed in the reply chain.
    // channelData.source is absent when omitted, null or an empty object.
    // An empty messagePayload.id is never inside a thread and does not fall through to replyToId.
    // A null replyToId on an invoke is absent.
    [Theory]
    [InlineData("typed-message", "105", "100", null, null, true)]
    [InlineData("typed-message", "105", "100", null, "null", true)]
    [InlineData("typed-message", "105", "100", null, "{}", true)]
    [InlineData("typed-message", "105", "100", "100", null, true)]
    [InlineData("typed-message", "105", "100", "100", "null", true)]
    [InlineData("typed-message", "105", "100", "100", "{}", true)]
    [InlineData("typed-message", "105", "100", "100", "{\"name\":\"message\"}", false)]
    [InlineData("typed-message", "105", "100", "105", "{}", true)]
    [InlineData("typed-message", "105", "100", "105", "{\"name\":\"message\"}", true)]
    [InlineData("contextless-invoke", null, "100", null, null, true)]
    [InlineData("contextless-invoke", null, null, null, null, false)]
    [InlineData("card-invoke", "105", "100", null, null, true)]
    [InlineData("card-invoke", "100", "100", null, null, false)]
    [InlineData("message-action", "", "100", null, null, false)]
    [InlineData("message-action", "", "100", "105", null, false)]
    [InlineData("message-action", null, "100", "105", null, true)]
    [InlineData("message-action", null, "100", "100", null, false)]
    [InlineData("message-action", null, "100", null, null, true)]
    [InlineData("typed-message", "100", "100", null, "null", false)]
    [InlineData("typed-message", "100", "100", null, "{}", false)]
    [InlineData("typed-message", "100", "100", "105", "{}", false)]
    [InlineData("typed-message", "105", "100", "100", "{\"name\":\"\"}", true)]
    [InlineData("card-invoke", "", "100", null, null, false)]
    [InlineData("message-action", "100", "100", null, null, false)]
    [InlineData("message-action", "105", "100", "100", null, true)]
    public async Task Send_ParsedPayloadNullAndEmptyFields_AreClassifiedAsDocumented(string shape, string? messageId, string? replyChainId, string? replyToId, string? sourceJson, bool placed)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId, replyChainId, replyToId, sourceJson: sourceJson));

        await context.SendAsync("hi");

        Assert.Equal(placed ? 1 : 0, harness.Reply.Calls);
        Assert.Equal(placed ? 0 : 1, harness.Send.Calls);
        if (placed)
        {
            Assert.Equal(ChatId, harness.Reply.ConversationId);
            Assert.Equal(replyChainId, harness.Reply.ActivityId);
        }
        else
        {
            Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        }
    }

    [Theory]
    [InlineData("typed-message", "105", "100", null, null, true)]
    [InlineData("typed-message", "105", "100", null, "null", true)]
    [InlineData("typed-message", "105", "100", null, "{}", true)]
    [InlineData("typed-message", "105", "100", "100", null, true)]
    [InlineData("typed-message", "105", "100", "100", "null", true)]
    [InlineData("typed-message", "105", "100", "100", "{}", true)]
    [InlineData("typed-message", "105", "100", "100", "{\"name\":\"message\"}", true)]
    [InlineData("typed-message", "105", "100", "105", "{}", true)]
    [InlineData("typed-message", "105", "100", "105", "{\"name\":\"message\"}", true)]
    [InlineData("contextless-invoke", null, "100", null, null, true)]
    [InlineData("contextless-invoke", null, null, null, null, false)]
    [InlineData("card-invoke", "105", "100", null, null, true)]
    [InlineData("card-invoke", "100", "100", null, null, true)]
    [InlineData("message-action", "", "100", null, null, false)]
    [InlineData("message-action", "", "100", "105", null, false)]
    [InlineData("message-action", null, "100", "105", null, true)]
    [InlineData("message-action", null, "100", "100", null, true)]
    [InlineData("message-action", null, "100", null, null, true)]
    [InlineData("typed-message", "100", "100", null, "null", true)]
    [InlineData("typed-message", "100", "100", null, "{}", true)]
    [InlineData("typed-message", "100", "100", "105", "{}", true)]
    [InlineData("typed-message", "105", "100", "100", "{\"name\":\"\"}", true)]
    [InlineData("card-invoke", "", "100", null, null, false)]
    [InlineData("message-action", "100", "100", null, null, true)]
    [InlineData("message-action", "105", "100", "100", null, true)]
    public async Task CreateFromContext_ParsedPayloadNullAndEmptyFields_UseThreadPlacement(string shape, string? messageId, string? replyChainId, string? replyToId, string? sourceJson, bool placed)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId, replyChainId, replyToId, sourceJson: sourceJson));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(placed ? 1 : 0, harness.Reply.Calls);
        Assert.Equal(placed ? 0 : 1, harness.Send.Calls);
        if (placed)
        {
            Assert.Equal(ChatId, harness.Reply.ConversationId);
            Assert.Equal(replyChainId, harness.Reply.ActivityId);
        }
        else
        {
            Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        }
    }

    // value.messagePayload that is not an object, or whose id is not a string, falls back to replyToId and never throws.
    [Theory]
    [InlineData("\"text\"", "105", true)]
    [InlineData("5", "105", true)]
    [InlineData("true", "105", true)]
    [InlineData("[1, 2]", "105", true)]
    [InlineData("null", "105", true)]
    [InlineData("\"text\"", "100", false)]
    [InlineData("{\"id\":100}", "100", false)]
    [InlineData("{\"id\":105}", "100", false)]
    public async Task Send_InvokeWithAMessagePayloadThatIsNotAnObjectWithAStringId_FallsBackToReplyToId(string messagePayloadJson, string replyToId, bool placed)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("select-item", messagePayloadJson, "100", replyToId));

        await context.SendAsync("hi");

        Assert.Equal(placed ? 1 : 0, harness.Reply.Calls);
        Assert.Equal(placed ? 0 : 1, harness.Send.Calls);
    }

    [Theory]
    [InlineData("\"text\"", "105", true)]
    [InlineData("5", "105", true)]
    [InlineData("true", "105", true)]
    [InlineData("[1, 2]", "105", true)]
    [InlineData("null", "105", true)]
    [InlineData("\"text\"", "100", true)]
    [InlineData("{\"id\":100}", "100", true)]
    [InlineData("{\"id\":105}", "100", true)]
    public async Task CreateFromContext_InvokeWithAMessagePayloadThatIsNotAnObjectWithAStringId_FallsBackToReplyToId(string messagePayloadJson, string replyToId, bool placed)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("select-item", messagePayloadJson, "100", replyToId));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(placed ? 1 : 0, harness.Reply.Calls);
        Assert.Equal(placed ? 0 : 1, harness.Send.Calls);
    }

    [Theory]
    [InlineData("conversationUpdate")]
    [InlineData("installationUpdate")]
    [InlineData("event")]
    public async Task Send_OtherInboundActivity_SendsToInboundConversation(string type)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("other", messageId: "105", replyChainId: "100", type: type));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("card-message")]
    [InlineData("card-invoke")]
    [InlineData("reaction")]
    public async Task Send_ShapeInAGroupChat_IsPlacedByShape(string shape)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId: "105", replyChainId: "100", conversationType: "groupChat"));

        await context.SendAsync("hi");

        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_GroupChatWithoutAReplyChain_SendsToInboundConversation()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("card-message", messageId: "105", replyChainId: null, conversationType: "groupChat"));

        await context.SendAsync("hi");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("card-invoke")]
    [InlineData("reaction")]
    public async Task Send_InvokeOrReactionInAChannel_SendsToInboundConversation(string shape)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape(shape, messageId: "105", replyChainId: "100", conversationType: "channel"));

        await context.SendAsync("hi");

        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("card-invoke", "105", "100", true)]
    [InlineData("card-invoke", "100", "100", false)]
    [InlineData("message-action", "105", "100", true)]
    [InlineData("message-action", "100", "100", false)]
    [InlineData("contextless-invoke", null, "100", true)]
    [InlineData("contextless-invoke", null, null, false)]
    public async Task Send_FromATypedInvokeHandler_IsPlacedPerTheInboundShape(string shape, string? messageId, string? replyChainId, bool placed)
    {
        Harness harness = CreateHarness();
        TeamsBotApplication app = harness.App;

        switch (shape)
        {
            case "card-invoke":
                app.OnAdaptiveCardAction(async (ctx, ct) =>
                {
                    await ctx.SendAsync("hi", ct);
                    return new InvokeResponse(200);
                });
                break;
            case "message-action":
                app.OnSubmitAction(async (ctx, ct) =>
                {
                    await ctx.SendAsync("hi", ct);
                    return new InvokeResponse<MessageExtensionActionResponse>(200);
                });
                break;
            default:
                app.OnTaskFetch(async (ctx, ct) =>
                {
                    await ctx.SendAsync("hi", ct);
                    return new InvokeResponse<TaskModuleResponse>(200);
                });
                break;
        }

        await app.Router.DispatchWithReturnAsync(new Context<TeamsActivity>(app, Shape(shape, messageId, replyChainId)));

        Assert.Equal(placed ? 1 : 0, harness.Reply.Calls);
        Assert.Equal(placed ? 0 : 1, harness.Send.Calls);
        if (placed)
        {
            Assert.Equal(ChatId, harness.Reply.ConversationId);
            Assert.Equal(replyChainId, harness.Reply.ActivityId);
        }
        else
        {
            Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        }
    }

    [Fact]
    public async Task Send_CardMessageInAChannel_RepliesInTheReplyChainOfTheThread()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, Shape("card-message", messageId: "105", replyChainId: "100", conversationType: "channel"));

        await context.SendAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
    }

    [Fact]
    public async Task Send_ExplicitlyTargetedMessageInsideReplyChain_RepliesInThatChainAsTargeted()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } }));

        await context.SendAsync(new MessageActivityInput()
            .WithText("only you")
            .WithRecipient(new TeamsChannelAccount { Id = "user-1" }, isTargeted: true));

        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.True(harness.Reply.IsTargeted);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Reply_InboundInsideReplyChain_KeepsTheQuoteAndReplyInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "1793257586005",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } }));

        await context.ReplyAsync("hi");

        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Contains("quotedReply", harness.Reply.Activity!.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_ReplyChainCallDoesNotSetReplyToId()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } }));

        await context.SendAsync("hi");

        Assert.Null(harness.Reply.Activity?.ReplyToId);
    }

    [Fact]
    public async Task Send_PersonalInboundInsideReplyChain_RepliesInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } },
            conversationType: "personal"));

        await context.SendAsync("hi");

        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_GroupChatPayloadWithChatIdAndReplyChainId_RepliesInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: GroupChatId,
            id: "reply-2",
            channelData: new { chat = new { id = GroupChatId }, replyChain = new { id = "root-1" } },
            conversationType: "groupChat"));

        await context.SendAsync("hi");

        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_MeetingChatPayloadWithChatIdAndReplyChainId_RepliesInThatChain()
    {
        const string MeetingChatId = "19:meeting_abc@thread.v2";
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: MeetingChatId,
            id: "reply-2",
            channelData: new { chat = new { id = MeetingChatId }, replyChain = new { id = "root-1" }, meeting = new { id = "meeting-1" } },
            conversationType: "groupChat"));

        await context.SendAsync("hi");

        Assert.Equal(MeetingChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_GroupChatPayloadWithChatIdAndReplyChainId_TargetedMessageRepliesInThatChainAsTargeted()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: GroupChatId,
            id: "reply-2",
            channelData: new { chat = new { id = GroupChatId }, replyChain = new { id = "root-1" } },
            conversationType: "groupChat"));

        await context.SendAsync(new MessageActivityInput()
            .WithText("only you")
            .WithRecipient(new TeamsChannelAccount { Id = "user-1" }, isTargeted: true));

        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.True(harness.Reply.IsTargeted);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Reply_GroupChatPayloadWithChatIdAndReplyChainId_QuotesAndRepliesInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: GroupChatId,
            id: "1793257586005",
            channelData: new { chat = new { id = GroupChatId }, replyChain = new { id = "root-1" } },
            conversationType: "groupChat"));

        await context.ReplyAsync("hi");

        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Contains("quotedReply", harness.Reply.Activity!.ToJson(), StringComparison.Ordinal);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_ChannelReplyChainRouteNotFound_SendsToInboundConversationInstead()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        SendActivityResponse? response = await context.SendAsync("hi");

        Assert.Equal("sent-id", response?.Id);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.False(harness.Send.IsTargeted);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Send_PersonalReplyChainRouteRejected_PropagatesWithoutSendingToTheInboundConversation(HttpStatusCode statusCode)
    {
        Harness harness = CreateHarness(statusCode);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } },
            conversationType: "personal"));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.SendAsync("hi"));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Send_GroupChatReplyChainRouteRejected_PropagatesWithoutSendingToTheInboundConversation(HttpStatusCode statusCode)
    {
        Harness harness = CreateHarness(statusCode);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: GroupChatId,
            id: "reply-2",
            channelData: new { chat = new { id = GroupChatId }, replyChain = new { id = "root-1" } },
            conversationType: "groupChat"));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.SendAsync("hi"));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_ChannelReplyChainRouteNotFound_KeepsATargetedMessageTargeted()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        await context.SendAsync(new MessageActivityInput()
            .WithText("only you")
            .WithRecipient(new TeamsChannelAccount { Id = "user-1" }, isTargeted: true));

        Assert.True(harness.Reply.IsTargeted);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.True(harness.Send.IsTargeted);
    }

    [Fact]
    public async Task Reply_ChannelReplyChainRouteNotFound_SendsTheQuotedMessageToTheInboundConversation()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        await context.ReplyAsync("hi");

        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.Contains("quotedReply", harness.Send.Activity!.ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Send_ChannelReplyChainCallFailsWithAnotherError_PropagatesWithoutFallingBack(HttpStatusCode statusCode)
    {
        Harness harness = CreateHarness(statusCode);
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.SendAsync("hi"));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_ChannelReplyChainCallFailsWithANonHttpError_PropagatesWithoutFallingBack()
    {
        Harness harness = CreateHarness(replyFailure: new InvalidOperationException("boom"));
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.SendAsync("hi"));

        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Send_ChannelFallbackAfterNotFoundFails_PropagatesTheFallbackError()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound, sendFailure: new HttpRequestException("boom", null, HttpStatusCode.Forbidden));
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.SendAsync("hi"));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task Reply_ChannelFallbackAfterNotFoundFails_PropagatesTheFallbackError()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound, sendFailure: new HttpRequestException("boom", null, HttpStatusCode.InternalServerError));
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.ReplyAsync("hi"));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
    }

    [Theory]
    [InlineData("null", true)]
    [InlineData("empty", true)]
    [InlineData("null-placement", true)]
    [InlineData("thread", true)]
    [InlineData("enum-default", true)]
    [InlineData("match-level", false)]
    [InlineData("default", true)]
    public async Task CreateFromContext_OptionsSelectPlacementWithThreadDefault(string choice, bool threaded)
    {
        foreach (string chat in new[] { "personal", "group" })
        {
            Harness harness = CreateHarness(replyMode: ReplyMode.Quote);
            Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", chat));
            CreateStreamOptions? options = choice switch
            {
                "null" => null,
                "empty" => new(),
                "null-placement" => new() { Placement = null },
                "thread" => new() { Placement = StreamPlacement.Thread },
                "enum-default" => new() { Placement = default(StreamPlacement) },
                _ => new() { Placement = StreamPlacement.MatchLevel }
            };
            Func<Context<TeamsActivity>, TeamsStreamingWriter> oldFactory = TeamsStreamingWriter.CreateFromContext;
            TeamsStreamingWriter writer = choice == "default" ? oldFactory(context) : TeamsStreamingWriter.CreateFromContext(context, options);
            Assert.Equal(0, harness.Reply.Calls + harness.Send.Calls);

            await writer.AppendResponseAsync("Answer");

            Assert.Equal(threaded ? 1 : 0, harness.Reply.Calls);
            Assert.Equal(threaded ? 0 : 1, harness.Send.Calls);
            Assert.Equal(threaded ? chat == "group" ? GroupChatId : ChatId : context.Activity.Conversation!.Id,
                threaded ? harness.Reply.ConversationId : harness.Send.ConversationId);
            if (threaded)
                Assert.Equal("100", harness.Reply.ActivityId);
        }
    }

    [Theory]
    [MemberData(nameof(TopLevelChatShapes))]
    public async Task CreateFromContext_Default_ReusesOriginEligibilityAcrossChatActivities(string shape, string chat)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape(shape, chat));

        await TeamsStreamingWriter.CreateFromContext(context).AppendResponseAsync("Answer");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(chat == "group" ? GroupChatId : ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData("targeted")]
    [InlineData("missing-chat")]
    [InlineData("blank-chat")]
    [InlineData("missing-root")]
    [InlineData("blank-root")]
    [InlineData("zero-root")]
    [InlineData("opaque-root")]
    public async Task CreateFromContext_Default_DoesNotBypassOriginEligibility(string shape)
    {
        Harness harness = CreateHarness();
        TeamsActivity activity = TopLevelChatShape("typed-message", "personal");
        switch (shape)
        {
            case "targeted": activity.Recipient!.IsTargeted = true; break;
            case "missing-chat": activity.ChannelData!.Chat = null; break;
            case "blank-chat": activity.ChannelData!.Chat = new ChatInfo(" ", null); break;
            case "missing-root": activity.ChannelData!.ReplyChain = null; break;
            case "blank-root": activity.ChannelData!.ReplyChain = new ReplyChainInfo(" "); break;
            case "zero-root": activity.Id = "0"; activity.ChannelData!.ReplyChain = new ReplyChainInfo("0"); break;
            case "opaque-root": activity.Id = "opaque"; activity.ChannelData!.ReplyChain = new ReplyChainInfo("opaque"); break;
        }

        await TeamsStreamingWriter.CreateFromContext(new Context<TeamsActivity>(harness.App, activity)).AppendResponseAsync("Answer");

        Assert.Equal(0, harness.Reply.Calls);
        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
    }

    [Theory]
    [InlineData("personal", false)]
    [InlineData("groupChat", false)]
    [InlineData("channel", false)]
    [InlineData("channel", true)]
    [InlineData("invoke", false)]
    public async Task CreateFromContext_BothOptions_PreserveExistingThreadAndChannelPlacement(string scope, bool root)
    {
        foreach (StreamPlacement placement in new[] { StreamPlacement.MatchLevel, StreamPlacement.Thread })
        {
            Harness harness = CreateHarness();
            TeamsActivity activity = scope == "invoke"
                ? Shape("card-invoke", messageId: null, replyChainId: "100")
                : Shape("typed-message", messageId: root ? "100" : "105", replyChainId: "100",
                    conversationType: scope, chatId: scope == "groupChat" ? GroupChatId : ChatId);

            await TeamsStreamingWriter.CreateFromContext(new Context<TeamsActivity>(harness.App, activity),
                new() { Placement = placement }).AppendResponseAsync("Answer");

            Assert.Equal(1, harness.Reply.Calls);
            Assert.Equal(scope == "channel" ? ChannelId : scope == "groupChat" ? GroupChatId : ChatId, harness.Reply.ConversationId);
            Assert.Equal("100", harness.Reply.ActivityId);
            Assert.Equal(0, harness.Send.Calls);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(42)]
    public async Task CreateFromContext_InvalidPlacement_IsRejectedBeforeConstructionOrSending(int value)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "personal"));
        TeamsConversation? conversation = context.Activity.Conversation;
        context.Activity.Conversation = null;

        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            TeamsStreamingWriter.CreateFromContext(context, new() { Placement = (StreamPlacement)value }));

        Assert.Equal("options", error.ParamName);
        Assert.Equal((StreamPlacement)value, error.ActualValue);
        Assert.Equal(0, harness.Reply.Calls + harness.Send.Calls);
        context.Activity.Conversation = conversation;
        await TeamsStreamingWriter.CreateFromContext(context, null).AppendResponseAsync("Valid");
        Assert.Equal(1, harness.Reply.Calls);
    }

    [Fact]
    public void CreateFromContext_OptionsOverload_RequiresItsSecondArgumentAndChecksContext()
    {
        System.Reflection.MethodInfo overload = Assert.Single(typeof(TeamsStreamingWriter).GetMethods(),
            method => method.Name == nameof(TeamsStreamingWriter.CreateFromContext) && method.GetParameters().Length == 2);
        Assert.False(overload.GetParameters()[1].IsOptional);
        ArgumentNullException error = Assert.Throws<ArgumentNullException>(() =>
            TeamsStreamingWriter.CreateFromContext<TeamsActivity>(null!, new()));
        Assert.Equal("context", error.ParamName);
    }

    [Fact]
    public async Task CreateFromContext_ChannelInboundInsideThread_StartsTheStreamInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_ChannelRootPost_StartsTheStreamInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: ChannelThreadConversationId,
            id: "root-1",
            channelData: new { channel = new { id = ChannelId }, replyChain = new { id = "root-1" } },
            conversationType: "channel"));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChannelId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_InboundInsideReplyChain_StartsTheStreamInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(InboundInThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_InboundInsideReplyChain_StartsTheStreamAtTheInboundServiceUrl()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(InboundInThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(Harness.ServiceUrl, harness.Reply.ServiceUrl);
    }

    [Fact]
    public async Task CreateFromContext_InboundInsideReplyChain_TheChunkAndFinalUseTheSameChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(InboundInThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");
        await writer.FinalizeResponseAsync();

        Assert.Equal(2, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Contains("\"streamType\": \"final\"", harness.Reply.Activity!.ToJson(), StringComparison.Ordinal);
        Assert.Contains("\"streamId\": \"reply-id\"", harness.Reply.Activity!.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateFromContext_FirstChunkTimesOut_FinalizeStartsTheMessageInTheReplyChain()
    {
        Harness harness = CreateHarness(replyFailureByCall: call => call == 1
            ? new HttpRequestException("Forbidden: exceeded streaming time", null, HttpStatusCode.Forbidden)
            : null);
        Context<MessageActivity> context = harness.ContextFor(InboundInThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");
        Assert.True(writer.TimedOut);
        await writer.FinalizeResponseAsync();

        Assert.Equal(2, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_WriterLogsThroughTheBotApplicationLogger()
    {
        Mock<ILogger<TeamsBotApplication>> logger = new();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        Harness harness = CreateHarness(logger: logger.Object);
        Context<MessageActivity> context = harness.ContextFor(InboundInThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");
        await writer.FinalizeResponseAsync();

        logger.Verify(
            l => l.Log(
                LogLevel.Debug,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("Finalizing stream", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task CreateFromContext_InboundTopLevelMessage_StartsTheStreamInAThread()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "100",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "100" } }));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_GroupChatPayloadWithChatIdAndReplyChainId_StartsTheStreamInThatChain()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: GroupChatId,
            id: "reply-2",
            channelData: new { chat = new { id = GroupChatId }, replyChain = new { id = "root-1" } },
            conversationType: "groupChat"));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData("{ \"chat\": { \"id\": \"" + ChatId + "\" } }")]
    [InlineData("{ \"replyChain\": { \"id\": \"root-1\" } }")]
    [InlineData("{ \"chat\": { \"id\": \" \" }, \"replyChain\": { \"id\": \"root-1\" } }")]
    [InlineData("{ \"chat\": { \"id\": \"" + ChatId + "\" }, \"replyChain\": { \"id\": \" \" } }")]
    [InlineData("{}")]
    public async Task CreateFromContext_PayloadMissingAnIdOrWithABlankOne_StartsTheStreamInTheInboundConversation(string channelDataJson)
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "reply-2",
            channelData: JsonDocument.Parse(channelDataJson).RootElement));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(0, harness.Reply.Calls);
        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
    }

    [Fact]
    public async Task CreateFromContext_ChannelWithABlankChannelId_StartsTheStreamInTheInboundConversation()
    {
        Harness harness = CreateHarness();
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: ChannelThreadConversationId,
            id: "reply-2",
            channelData: new { channel = new { id = " " }, replyChain = new { id = "root-1" } },
            conversationType: "channel"));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(0, harness.Reply.Calls);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
    }

    [Fact]
    public async Task CreateFromContext_ChannelReplyChainRouteNotFound_StartsTheStreamInTheInboundConversation()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: ChannelThreadConversationId,
            id: "reply-2",
            channelData: new { channel = new { id = ChannelId }, replyChain = new { id = "1680000000000" } },
            conversationType: "channel"));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        await writer.AppendResponseAsync("hello");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
    }

    [Fact]
    public async Task CreateFromContext_ChannelReplyChainRouteBadRequest_PropagatesWithoutStartingTheStreamInTheConversation()
    {
        Harness harness = CreateHarness(HttpStatusCode.BadRequest);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: ChannelThreadConversationId,
            id: "reply-2",
            channelData: new { channel = new { id = ChannelId }, replyChain = new { id = "1680000000000" } },
            conversationType: "channel"));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => writer.AppendResponseAsync("hello"));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task CreateFromContext_GroupChatReplyChainRouteRejected_PropagatesWithoutStartingTheStreamInTheConversation(HttpStatusCode statusCode)
    {
        Harness harness = CreateHarness(statusCode);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: GroupChatId,
            id: "reply-2",
            channelData: new { chat = new { id = GroupChatId }, replyChain = new { id = "1680000000000" } },
            conversationType: "groupChat"));
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => writer.AppendResponseAsync("hello"));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_ChannelReplyChainRouteNotFoundForANonNumericId_Propagates()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(InboundInChannelThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => writer.AppendResponseAsync("hello"));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task CreateFromContext_ReplyChainRouteNotFound_PropagatesWithoutStartingTheStreamInTheConversation()
    {
        Harness harness = CreateHarness(HttpStatusCode.NotFound);
        Context<MessageActivity> context = harness.ContextFor(InboundInThread());
        TeamsStreamingWriter writer = TeamsStreamingWriter.CreateFromContext(context);

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => writer.AppendResponseAsync("hello"));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task PlanCompleteAsync_InboundInsideReplyChainInAChat_RepliesInThatChain()
    {
        Harness harness = CreateHarness();
        Plan plan = Plan.CreateFromContext(harness.ContextFor(InboundInThread()));

        await plan.CompleteAsync("Done");

        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("root-1", harness.Reply.ActivityId);
        Assert.Equal("1793257586005", harness.Reply.Activity!.ReplyToId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task PlanCompleteAsync_InboundTopLevelChatMessage_SendsToInboundConversation()
    {
        Harness harness = CreateHarness();
        Plan plan = Plan.CreateFromContext(harness.ContextFor(Inbound(
            conversationId: OpaqueConversationId,
            id: "root-1",
            channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } })));

        await plan.CompleteAsync("Done");

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task PlanCompleteAsync_InboundInAChannel_SendsToInboundConversation()
    {
        Harness harness = CreateHarness();
        Plan plan = Plan.CreateFromContext(harness.ContextFor(InboundInChannelThread()));

        await plan.CompleteAsync("Done");

        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task PlanTypingUpdates_InboundInsideReplyChainInAChat_SendToInboundConversation()
    {
        Harness harness = CreateHarness();
        Plan plan = Plan.CreateFromContext(harness.ContextFor(InboundInThread()));

        await plan.StartAsync([]);

        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("chat thread message")]
    [InlineData("top-level chat message")]
    [InlineData("channel message")]
    [InlineData("channel edit")]
    public async Task Reply_ThreadMode_LeavesOutTheQuote(string shape)
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape(shape));

        await context.ReplyAsync("hi");

        Assert.False(IsQuoted(harness));
    }

    [Theory]
    [InlineData(ReplyMode.Combined, "chat thread message")]
    [InlineData(ReplyMode.Combined, "top-level chat message")]
    [InlineData(ReplyMode.Combined, "channel message")]
    [InlineData(ReplyMode.Combined, "channel edit")]
    [InlineData(ReplyMode.Quote, "chat thread message")]
    [InlineData(ReplyMode.Quote, "top-level chat message")]
    [InlineData(ReplyMode.Quote, "channel message")]
    [InlineData(ReplyMode.Quote, "channel edit")]
    public async Task Reply_CombinedAndQuoteModes_KeepTheQuote(ReplyMode mode, string shape)
    {
        Harness harness = CreateHarness(replyMode: mode);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape(shape));

        await context.ReplyAsync("hi");

        Assert.True(IsQuoted(harness));
    }

    [Theory]
    [InlineData("chat thread message")]
    [InlineData("channel message")]
    public async Task Reply_QuoteModeInsideAThread_StaysInThatThread(string shape)
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Quote);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape(shape));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(shape == "channel message" ? ChannelId : ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
        Assert.True(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_ThreadModeInsideAChatThread_IsStillPlacedInThatChain()
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape("chat thread message"));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
        Assert.False(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_ThreadModeOnAChannelActivityWithoutAReplyChainId_KeepsTheQuote()
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, Shape("typed-message", messageId: "105", replyChainId: null, conversationType: "channel"));

        await context.ReplyAsync("hi");

        Assert.True(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_ThreadModeWithoutChatOrReplyChainIds_KeepsTheQuoteAndSendsToTheInboundConversation()
    {
        const string MeetingConversationId = "19:meeting_abc@thread.v2";
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<MessageActivity> context = harness.ContextFor(Inbound(
            conversationId: MeetingConversationId,
            id: "105",
            channelData: new { meeting = new { id = "meeting-1" } },
            conversationType: "groupChat"));

        await context.ReplyAsync("hi");

        Assert.True(IsQuoted(harness));
        Assert.Equal(MeetingConversationId, harness.Send.ConversationId);
    }

    [Theory]
    [InlineData("channel conversation type without a channel id")]
    [InlineData("channel conversation type with a chat id instead of a channel id")]
    [InlineData("channel id without a conversation type")]
    public async Task Reply_ThreadModeOnAPayloadThatIsNotPlaced_KeepsTheQuote(string shape)
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<MessageActivity> context = harness.ContextFor(shape switch
        {
            "channel id without a conversation type" => Inbound(
                conversationId: ChannelThreadConversationId,
                id: "105",
                channelData: new { channel = new { id = ChannelId }, replyChain = new { id = "100" } }),
            "channel conversation type with a chat id instead of a channel id" => Inbound(
                conversationId: ChannelThreadConversationId,
                id: "105",
                channelData: new { chat = new { id = ChatId }, replyChain = new { id = "100" } },
                conversationType: "channel"),
            _ => Inbound(
                conversationId: ChannelThreadConversationId,
                id: "105",
                channelData: new { channel = new { id = " " }, replyChain = new { id = "100" } },
                conversationType: "channel"),
        });

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(ChannelThreadConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
        Assert.True(IsQuoted(harness));
    }

    [Theory]
    [InlineData(ReplyMode.Quote, ReplyMode.Thread, "text", false)]
    [InlineData(ReplyMode.Quote, ReplyMode.Thread, "activity", false)]
    [InlineData(ReplyMode.Thread, ReplyMode.Quote, "text", true)]
    [InlineData(ReplyMode.Thread, ReplyMode.Quote, "activity", true)]
    public async Task Reply_PerCallMode_OverridesTheAppSetting(ReplyMode appMode, ReplyMode callMode, string overload, bool quoted)
    {
        Harness harness = CreateHarness(replyMode: appMode);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape("chat thread message"));
        ReplyOptions options = new() { Mode = callMode };

        await (overload == "text"
            ? context.ReplyAsync("hi", options)
            : context.ReplyAsync(new MessageActivityInput().WithText("hi"), options));

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(quoted, IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_OptionsWithoutAMode_UseTheAppSetting()
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape("chat thread message"));

        await context.ReplyAsync("hi", new ReplyOptions());

        Assert.False(IsQuoted(harness));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("activity")]
    [InlineData("text with null options")]
    [InlineData("activity with null options")]
    [InlineData("obsolete text")]
    public async Task Reply_EachOverloadWithoutAMode_FollowsTheAppSetting(string overload)
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape("chat thread message"));

#pragma warning disable CS0618 // the obsolete Reply(string) follows the app setting too
        await (overload switch
        {
            "text" => context.ReplyAsync("hi"),
            "activity" => context.ReplyAsync(new MessageActivityInput().WithText("hi")),
            "text with null options" => context.ReplyAsync("hi", null),
            "activity with null options" => context.ReplyAsync(new MessageActivityInput().WithText("hi"), null),
            _ => context.Reply("hi"),
        });
#pragma warning restore CS0618

        Assert.False(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_NoModeSet_QuotesByDefault()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape("chat thread message"));

        await context.ReplyAsync("hi");

        Assert.True(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_UnknownMode_ActsLikeCombined()
    {
        Harness harness = CreateHarness(replyMode: (ReplyMode)7);
        Context<TeamsActivity> context = new(harness.App, ReplyModeShape("chat thread message"));

        await context.ReplyAsync("hi");

        Assert.True(IsQuoted(harness));
    }

    public static TheoryData<string, string, ReplyMode?> TopLevelChatShapesInThreadingModes
    {
        get
        {
            TheoryData<string, string, ReplyMode?> data = new();
            foreach (ReplyMode? mode in new ReplyMode?[] { null, ReplyMode.Thread })
            {
                foreach ((string shape, string chat) in TopLevelChatCases)
                {
                    data.Add(shape, chat, mode);
                }
            }

            return data;
        }
    }

    public static TheoryData<string, string> TopLevelChatShapes
    {
        get
        {
            TheoryData<string, string> data = new();
            foreach ((string shape, string chat) in TopLevelChatCases)
            {
                data.Add(shape, chat);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(TopLevelChatShapesInThreadingModes))]
    public async Task Reply_TopLevelChatActivity_StartsAThreadUnderTheMessageItIsAbout(string shape, string chat, ReplyMode? mode)
    {
        Harness harness = CreateHarness(replyMode: mode);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape(shape, chat));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(chat == "group" ? GroupChatId : ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [MemberData(nameof(TopLevelChatShapes))]
    public async Task Reply_QuoteModeOnATopLevelChatActivity_StaysAtTopLevel(string shape, string chat)
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Quote);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape(shape, chat));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(chat == "group" ? GroupChatId : OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(ReplyMode.Combined, true)]
    [InlineData(ReplyMode.Thread, false)]
    [InlineData((ReplyMode)7, true)]
    public async Task Reply_TopLevelChatMessage_StartsAThreadQuotingByMode(ReplyMode? mode, bool quoted)
    {
        Harness harness = CreateHarness(replyMode: mode);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
        Assert.Equal(quoted ? "<quoted messageId=\"100\"/> hi" : "hi", Assert.IsType<MessageActivityInput>(harness.Reply.Activity).Text);
        Assert.Equal(quoted, IsQuoted(harness));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(ReplyMode.Thread, false)]
    public async Task Reply_TopLevelChatReaction_StartsAThreadQuotingTheReactedMessageByMode(ReplyMode? mode, bool quoted)
    {
        Harness harness = CreateHarness(replyMode: mode);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("reaction", "group"));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
        Assert.Equal(quoted ? "<quoted messageId=\"100\"/> hi" : "hi", Assert.IsType<MessageActivityInput>(harness.Reply.Activity).Text);
        Assert.Equal(quoted, IsQuoted(harness));
    }

    [Theory]
    [InlineData("personal")]
    [InlineData("group")]
    public async Task ApiUpdate_ReplyThatStartedAThread_GoesToTheInboundConversation(string chat)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", chat));
        SendActivityResponse? sent = await context.ReplyAsync("Working on it");

        // The context has no update method, so an app updates a sent activity through Context.Api with a conversation id it chooses.
        await context.Api.Conversations.UpdateActivityAsync(context.Activity.Conversation!.Id!, sent!.Id!, new MessageActivityInput().WithText("Done"));

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(chat == "group" ? GroupChatId : ChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(1, harness.Update.Calls);
        Assert.Equal(chat == "group" ? GroupChatId : OpaqueConversationId, harness.Update.ConversationId);
        Assert.Equal("reply-id", harness.Update.ActivityId);
        Assert.Equal(Harness.ServiceUrl, harness.Update.ServiceUrl);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("activity")]
    [InlineData("text with options")]
    [InlineData("activity with options")]
    [InlineData("obsolete text")]
    public async Task Reply_EachOverloadOnATopLevelChatMessage_StartsAThread(string overload)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

#pragma warning disable CS0618 // the obsolete Reply(string) starts a thread too
        await (overload switch
        {
            "text" => context.ReplyAsync("hi"),
            "activity" => context.ReplyAsync(new MessageActivityInput().WithText("hi")),
            "text with options" => context.ReplyAsync("hi", new ReplyOptions()),
            "activity with options" => context.ReplyAsync(new MessageActivityInput().WithText("hi"), new ReplyOptions()),
            _ => context.Reply("hi"),
        });
#pragma warning restore CS0618

        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData(ReplyMode.Quote, ReplyMode.Thread, true)]
    [InlineData(ReplyMode.Combined, ReplyMode.Quote, false)]
    public async Task Reply_PerCallModeOnATopLevelChatMessage_DecidesWhetherItStartsAThread(ReplyMode appMode, ReplyMode callMode, bool threaded)
    {
        Harness harness = CreateHarness(replyMode: appMode);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.ReplyAsync("hi", new ReplyOptions { Mode = callMode });

        Assert.Equal(threaded ? 1 : 0, harness.Reply.Calls);
        Assert.Equal(threaded ? 0 : 1, harness.Send.Calls);
    }

    [Theory]
    [InlineData("card message with an f: replyToId")]
    [InlineData("card message without a replyToId")]
    [InlineData("invoke with an encrypted replyToId")]
    [InlineData("reaction without a replyToId")]
    [InlineData("invoke whose replyToId and reply chain id are both f:root")]
    [InlineData("payload without a reply chain id")]
    [InlineData("payload without a chat id")]
    public async Task Reply_TopLevelChatActivityWithoutAMessageThatCanBeAThreadRoot_StaysAtTopLevel(string shape)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, shape switch
        {
            "card message with an f: replyToId" => Shape("card-message", messageId: null, replyChainId: "100", replyToId: "f:7be43fc9", conversationType: "personal"),
            "card message without a replyToId" => Shape("card-message", messageId: null, replyChainId: "100", conversationType: "personal"),
            "invoke with an encrypted replyToId" => Shape("card-invoke", messageId: null, replyChainId: "100", replyToId: "1:abc", conversationType: "personal"),
            "reaction without a replyToId" => Shape("other", messageId: "100", replyChainId: "100", type: "messageReaction", conversationType: "personal"),
            "invoke whose replyToId and reply chain id are both f:root" => Shape("card-invoke", messageId: null, replyChainId: "f:root", replyToId: "f:root", conversationType: "personal"),
            "payload without a reply chain id" => Inbound(conversationId: OpaqueConversationId, id: "100", channelData: new { chat = new { id = ChatId } }, conversationType: "personal"),
            _ => Inbound(conversationId: OpaqueConversationId, id: "100", channelData: new { replyChain = new { id = "100" } }, conversationType: "personal"),
        });

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Fact]
    public async Task Reply_ThreadModeOnATopLevelChatActivityThatCannotStartAThread_StaysAtTopLevelWithTheQuote()
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, Shape("other", messageId: "100", replyChainId: "100", type: "messageReaction", conversationType: "personal"));

        await context.ReplyAsync("hi");

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(OpaqueConversationId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
        Assert.Equal("<quoted messageId=\"100\"/> hi", Assert.IsType<MessageActivityInput>(harness.Send.Activity).Text);
        Assert.True(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_TypingActivityOnATopLevelChatMessage_IsNeitherThreadedNorQuoted()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.ReplyAsync(new MessageActivityInput { Type = TeamsActivityTypes.Typing });

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        Assert.Equal(TeamsActivityTypes.Typing, harness.Send.Activity!.Type);
        Assert.Equal(0, harness.Reply.Calls);
        Assert.False(IsQuoted(harness));
    }

    [Fact]
    public async Task Quote_TypingActivity_IsSentWithoutAQuote()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.QuoteAsync("100", new MessageActivityInput { Type = TeamsActivityTypes.Typing });

        Assert.Equal(TeamsActivityTypes.Typing, harness.Send.Activity!.Type);
        Assert.False(IsQuoted(harness));
    }

    [Fact]
    public async Task Quote_TopLevelChatMessage_StaysAtTopLevel()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.QuoteAsync("100", "hi");

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
        Assert.True(IsQuoted(harness));
    }

#pragma warning disable CS0618 // the obsolete Reply(MessageActivity) keeps its own route
    [Fact]
    public async Task ObsoleteReplyWithAMessageActivity_TopLevelChatMessage_StaysAtTopLevel()
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.Reply(new MessageActivity("hello"));

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }
#pragma warning restore CS0618

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateFromContext_AndObsoleteStream_TopLevelChatMessage_StartInAThread(bool obsolete)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));
#pragma warning disable CS0618 // The compatibility entry point inherits the factory's placement.
        TeamsStreamingWriter writer = obsolete ? context.Stream() : TeamsStreamingWriter.CreateFromContext(context);
#pragma warning restore CS0618

        await writer.AppendResponseAsync("hello");

        Assert.Equal(GroupChatId, harness.Reply.ConversationId);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanCompleteAsync_TopLevelChatMessage_StartsAThreadUnlessTargeted(bool targeted)
    {
        Harness harness = CreateHarness();
        TeamsActivity inbound = TopLevelChatShape("typed-message", "group");
        if (targeted)
        {
            inbound.Recipient!.IsTargeted = true;
        }
        Plan plan = Plan.CreateFromContext(new Context<TeamsActivity>(harness.App, inbound));

        await plan.StartAsync([]);
        await plan.CompleteAsync("Done");

        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        if (targeted)
        {
            Assert.Equal(2, harness.Send.Calls);
            Assert.Equal(0, harness.Reply.Calls);
        }
        else
        {
            Assert.Equal(1, harness.Send.Calls);
            Assert.Equal(TeamsActivityTypes.Typing, harness.Send.Activity!.Type);
            Assert.Equal(1, harness.Reply.Calls);
            Assert.Equal(GroupChatId, harness.Reply.ConversationId);
            Assert.Equal("100", harness.Reply.ActivityId);
        }
    }

    [Fact]
    public async Task Send_AppThreadModeOnATopLevelChatMessage_StaysAtTopLevel()
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Thread);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        await context.SendAsync("hi");

        Assert.Equal(1, harness.Send.Calls);
        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
        Assert.False(IsQuoted(harness));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Reply_TopLevelGroupChatMessageThreadRejected_ThrowsWithoutSendingElsewhere(HttpStatusCode statusCode)
    {
        Harness harness = CreateHarness(statusCode);
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => context.ReplyAsync("hi"));

        Assert.Equal(statusCode, ex.StatusCode);
        Assert.Equal(1, harness.Reply.Calls);
        Assert.Equal("100", harness.Reply.ActivityId);
        Assert.Equal(0, harness.Send.Calls);
    }

    [Fact]
    public async Task Reply_TargetedTopLevelGroupChatMessage_DoesNotStartAThread()
    {
        Harness harness = CreateHarness();
        TeamsActivity inbound = TopLevelChatShape("typed-message", "group");
        inbound.Recipient!.IsTargeted = true;
        Context<TeamsActivity> context = new(harness.App, inbound);

        await context.ReplyAsync(new MessageActivityInput()
            .WithText("only you")
            .WithRecipient(new TeamsChannelAccount { Id = "user-1" }, isTargeted: true));

        Assert.Equal(1, harness.Send.Calls);
        Assert.True(harness.Send.IsTargeted);
        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
        Assert.False(IsQuoted(harness));
    }

    [Fact]
    public async Task Reply_TargetedTopLevelGroupChatMessageInQuoteMode_StaysAtTopLevelAsTargeted()
    {
        Harness harness = CreateHarness(replyMode: ReplyMode.Quote);
        TeamsActivity inbound = TopLevelChatShape("typed-message", "group");
        inbound.Recipient!.IsTargeted = true;
        Context<TeamsActivity> context = new(harness.App, inbound);

        await context.ReplyAsync(new MessageActivityInput()
            .WithText("only you")
            .WithRecipient(new TeamsChannelAccount { Id = "user-1" }, isTargeted: true));

        Assert.Equal(1, harness.Send.Calls);
        Assert.True(harness.Send.IsTargeted);
        Assert.Equal(GroupChatId, harness.Send.ConversationId);
        Assert.Equal(0, harness.Reply.Calls);
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("quote")]
    public async Task ReplyAndQuote_QuoteACopy_LeavingTheCallersMessageUnchanged(string method)
    {
        Harness harness = CreateHarness();
        Context<TeamsActivity> context = new(harness.App, TopLevelChatShape("typed-message", "group"));
        MessageActivityInput message = new MessageActivityInput().WithText("hi").AddEntity(new ClientInfoEntity { Locale = "en-US" });

        await (method == "reply" ? context.ReplyAsync(message) : context.QuoteAsync("100", message));

        Assert.Equal("hi", message.Text);
        Assert.IsType<ClientInfoEntity>(Assert.Single(message.Entities!));
        CoreActivityInput sentActivity = Assert.Single(new[] { harness.Reply.Activity, harness.Send.Activity }.OfType<CoreActivityInput>());
        TeamsActivityInput sent = Assert.IsAssignableFrom<TeamsActivityInput>(sentActivity);
        Assert.Single(sent.Entities!.OfType<ClientInfoEntity>());
        Assert.Single(sent.Entities!.OfType<QuotedReplyEntity>());
    }

    private static readonly (string Shape, string Chat)[] TopLevelChatCases =
        (from chat in new[] { "personal", "group" }
         from shape in new[] { "typed-message", "card-message", "card-invoke", "message-action", "reaction", "edit", "delete" }
         select (shape, chat)).ToArray();

    // An activity at top level in a chat, about the message with id 100, which is also channelData.replyChain.id.
    // In the 1:1 the chat id differs from the conversation id; in the group chat both are the group chat id.
    private static TeamsActivity TopLevelChatShape(string shape, string chat) => chat == "group"
        ? Shape(shape, messageId: "100", replyChainId: "100", conversationType: "groupChat", chatId: GroupChatId)
        : Shape(shape, messageId: "100", replyChainId: "100", conversationType: "personal");

    private static TeamsActivity ReplyModeShape(string shape) => shape switch
    {
        "chat thread message" => Shape("typed-message", messageId: "105", replyChainId: "100", conversationType: "personal"),
        "top-level chat message" => Shape("typed-message", messageId: "100", replyChainId: "100", conversationType: "groupChat"),
        "channel message" => Shape("typed-message", messageId: "105", replyChainId: "100", conversationType: "channel"),
        "channel edit" => Shape("edit", messageId: "105", replyChainId: "100", conversationType: "channel"),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
    };

    // Exactly one send is expected, on whichever route the reply took.
    private static bool IsQuoted(Harness harness)
    {
        CoreActivityInput sent = Assert.Single(new[] { harness.Reply.Activity, harness.Send.Activity }.OfType<CoreActivityInput>());
        return sent.ToJson().Contains("quotedReply", StringComparison.Ordinal);
    }

    private static MessageActivity InboundInChannelThread() => Inbound(
        conversationId: ChannelThreadConversationId,
        id: "1793257586005",
        channelData: new { channel = new { id = ChannelId }, replyChain = new { id = "root-1" } },
        conversationType: "channel");

    private static MessageActivity InboundInThread() => Inbound(
        conversationId: OpaqueConversationId,
        id: "1793257586005",
        channelData: new { chat = new { id = ChatId }, replyChain = new { id = "root-1" } },
        conversationType: "personal");

    private static MessageActivity Inbound(string conversationId, string id, object channelData, string? conversationType = null)
    {
        object conversation = conversationType is null
            ? new { id = conversationId }
            : new { id = conversationId, conversationType };
        string json = JsonSerializer.Serialize(new
        {
            type = "message",
            id,
            channelId = "msteams",
            serviceUrl = Harness.ServiceUrl.ToString(),
            from = new { id = "user-1", name = "User" },
            recipient = new { id = "bot-1", name = "Bot" },
            conversation,
            text = "inbound text",
            channelData,
        });

        return (MessageActivity)TeamsActivity.FromActivity(CoreActivity.FromJsonString(json));
    }

    private static TeamsActivity Shape(string shape, string? messageId, string? replyChainId, string? replyToId = null, string? type = null, string? conversationType = null, string? sourceJson = null, string? chatId = null)
    {
        bool inChannel = conversationType == "channel";
        Dictionary<string, object> channelData = new();
        if (inChannel)
        {
            channelData["channel"] = new { id = ChannelId };
        }
        else
        {
            channelData["chat"] = new { id = chatId ?? ChatId };
        }

        if (replyChainId is not null)
        {
            channelData["replyChain"] = new { id = replyChainId };
        }

        string activityType = "message";
        string id = "f:client-id";
        object? value = null;
        string? invokeName = null;
        switch (shape)
        {
            case "typed-message":
                id = messageId!;
                break;
            case "card-message":
                channelData["source"] = new { name = "message" };
                replyToId ??= messageId;
                break;
            case "card-invoke":
                activityType = "invoke";
                invokeName = "adaptiveCard/action";
                replyToId ??= messageId;
                break;
            case "message-action":
                activityType = "invoke";
                invokeName = "composeExtension/submitAction";
                value = new { messagePayload = new { id = messageId } };
                break;
            case "select-item":
                // messageId carries the raw JSON of value.messagePayload.
                activityType = "invoke";
                invokeName = "composeExtension/selectItem";
                value = JsonDocument.Parse("{\"messagePayload\":" + messageId + "}").RootElement;
                break;
            case "contextless-invoke":
                activityType = "invoke";
                invokeName = "task/fetch";
                break;
            case "reaction":
                // The service sends a reaction with its id equal to replyToId, the id of the reacted message.
                activityType = "messageReaction";
                id = messageId!;
                replyToId ??= messageId;
                break;
            case "edit":
                activityType = "messageUpdate";
                id = messageId!;
                break;
            case "delete":
                activityType = "messageDelete";
                id = messageId!;
                break;
            case "other":
                activityType = type!;
                id = messageId!;
                break;
        }

        if (sourceJson is not null)
        {
            channelData["source"] = JsonDocument.Parse(sourceJson).RootElement;
        }

        string conversationId = inChannel ? ChannelThreadConversationId : chatId ?? OpaqueConversationId;
        string json = JsonSerializer.Serialize(new
        {
            type = activityType,
            id,
            name = invokeName,
            replyToId,
            value,
            channelId = "msteams",
            serviceUrl = Harness.ServiceUrl.ToString(),
            from = new { id = "user-1", name = "User" },
            recipient = new { id = "bot-1", name = "Bot" },
            conversation = conversationType is null ? new { id = conversationId, conversationType = (string?)null } : new { id = conversationId, conversationType = (string?)conversationType },
            channelData,
        });

        return TeamsActivity.FromActivity(CoreActivity.FromJsonString(json));
    }

    private sealed class Capture
    {
        public int Calls { get; set; }
        public string? ConversationId { get; set; }
        public string? ActivityId { get; set; }
        public Uri? ServiceUrl { get; set; }
        public CoreActivityInput? Activity { get; set; }
        public bool IsTargeted { get; set; }
    }

    private sealed class Harness
    {
        public static readonly Uri ServiceUrl = new("https://smba.trafficmanager.net/test/");

        public required TeamsBotApplication App { get; init; }
        public required Capture Send { get; init; }
        public required Capture Reply { get; init; }
        public required Capture Update { get; init; }

        public Context<MessageActivity> ContextFor(MessageActivity inbound) => new(App, inbound);
    }

    private static Harness CreateHarness(HttpStatusCode? replyFailureStatus = null, Exception? replyFailure = null, Exception? sendFailure = null, Func<int, Exception?>? replyFailureByCall = null, ILogger<TeamsBotApplication>? logger = null, ReplyMode? replyMode = null)
    {
        if (replyFailureStatus is { } status)
        {
            replyFailure = new HttpRequestException($"Error replying to activity {status}.", null, status);
        }

        Mock<UserTokenClient> userTokenClient = new(
            new HttpClient(),
            new Mock<IConfiguration>().Object,
            NullLogger<UserTokenClient>.Instance);
        Mock<ConversationClient> conversationClient = new(new HttpClient(), NullLogger<ConversationClient>.Instance);
        Capture send = new();
        Capture reply = new();
        Capture update = new();

        conversationClient
            .Setup(c => c.SendActivityAsync(
                It.IsAny<string>(),
                It.IsAny<CoreActivityInput>(),
                It.IsAny<Uri>(),
                It.IsAny<bool>(),
                It.IsAny<BotRequestContext?>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, CoreActivityInput, Uri, bool, BotRequestContext?, Dictionary<string, string>?, CancellationToken>(
                (conversationId, activity, _, isTargeted, _, _, _) =>
                {
                    send.Calls++;
                    send.ConversationId = conversationId;
                    send.Activity = activity;
                    send.IsTargeted = isTargeted;
                })
            .Returns(() => sendFailure is null
                ? Task.FromResult<SendActivityResponse?>(new SendActivityResponse { Id = "sent-id" })
                : Task.FromException<SendActivityResponse?>(sendFailure));

        conversationClient
            .Setup(c => c.SendReplyChainActivityAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CoreActivityInput>(),
                It.IsAny<Uri>(),
                It.IsAny<bool>(),
                It.IsAny<BotRequestContext?>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, CoreActivityInput, Uri, bool, BotRequestContext?, Dictionary<string, string>?, CancellationToken>(
                (conversationId, activityId, activity, serviceUrl, isTargeted, _, _, _) =>
                {
                    reply.Calls++;
                    reply.ConversationId = conversationId;
                    reply.ActivityId = activityId;
                    reply.ServiceUrl = serviceUrl;
                    reply.Activity = activity;
                    reply.IsTargeted = isTargeted;
                })
            .Returns(() =>
            {
                Exception? failure = replyFailureByCall?.Invoke(reply.Calls) ?? replyFailure;
                return failure is null
                    ? Task.FromResult<SendActivityResponse?>(new SendActivityResponse { Id = "reply-id" })
                    : Task.FromException<SendActivityResponse?>(failure);
            });

        conversationClient
            .Setup(c => c.UpdateActivityAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CoreActivityInput>(),
                It.IsAny<Uri>(),
                It.IsAny<bool>(),
                It.IsAny<BotRequestContext?>(),
                It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, CoreActivityInput, Uri, bool, BotRequestContext?, Dictionary<string, string>?, CancellationToken>(
                (conversationId, activityId, activity, serviceUrl, isTargeted, _, _, _) =>
                {
                    update.Calls++;
                    update.ConversationId = conversationId;
                    update.ActivityId = activityId;
                    update.ServiceUrl = serviceUrl;
                    update.Activity = activity;
                    update.IsTargeted = isTargeted;
                })
            .Returns<string, string, CoreActivityInput, Uri, bool, BotRequestContext?, Dictionary<string, string>?, CancellationToken>(
                (_, activityId, _, _, _, _, _, _) => Task.FromResult(new UpdateActivityResponse { Id = activityId }));

        TeamsBotApplicationOptions options = new() { AppId = "test-app-id" };
        if (replyMode is { } mode)
        {
            options.ReplyMode = mode;
        }

        TeamsBotApplication app = new(
            new ApiClient(new HttpClient(), conversationClient.Object, userTokenClient.Object),
            new HttpContextAccessor(),
            logger ?? NullLogger<TeamsBotApplication>.Instance,
            options);

        return new Harness { App = app, Send = send, Reply = reply, Update = update };
    }
}
