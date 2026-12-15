// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Http;

namespace Microsoft.Teams.Apps;

/// <summary>
/// Manages the send loop for Teams streaming messages.
/// Callers append raw deltas; the writer accumulates them and sends the full
/// text so far on each update. Every chunk — informative, intermediate, and
/// final — is sent as a new POST with a shared <c>streamId</c>
/// so Teams renders them as a single progressively-updating bubble.
/// </summary>
/// <remarks>
/// Typical usage:
/// <code>
///     var writer = TeamsStreamingWriter.CreateFromContext(context);
///     await writer.SendInformativeUpdateAsync("Thinking…"); //optional placeholder while the bot thinks
///     await writer.AppendResponseAsync(" Hello");
///     await writer.AppendResponseAsync(", world");
///     await writer.FinalizeResponseAsync();            // sends accumulated " Hello, world"
/// </code>
///
/// To attach entities, attachments, suggested actions, or feedback to the final message,
/// build a <see cref="MessageActivityInput"/> using its fluent methods and pass it in.
/// If its <see cref="MessageActivityInput.Text"/> is null the writer fills in the accumulated streamed text.
/// <code>
///     MessageActivityInput final = new MessageActivityInput()
///         .AddAttachment(card)
///         .AddEntity(citation)
///         .AddFeedback(FeedbackTypes.Default);
///     await writer.FinalizeResponseAsync(final);
/// </code>
///
/// To stream content in a non-default <see cref="TextFormat"/> (ex. extended markdown), pass the
/// format on the chunk itself: use <see cref="AppendResponseAsync(MessageActivityInput, CancellationToken)"/>
/// with a <see cref="MessageActivityInput.TextFormat"/> set, or
/// <see cref="SendInformativeUpdateAsync(string, TextFormat, CancellationToken)"/> for an informative update.
/// The most recent streamed chunk's format is also used as the final message's format, unless the caller
/// sets <see cref="MessageActivityInput.TextFormat"/> explicitly on the activity passed to
/// <see cref="FinalizeResponseAsync"/>.
/// <code>
///     await writer.AppendResponseAsync(
///         new MessageActivityInput().WithText("- [x] Rendered as extended markdown", TextFormats.ExtendedMarkdown));
///     await writer.FinalizeResponseAsync();
/// </code>
///
/// The caller awaits <see cref="FinalizeResponseAsync"/> to finish each response; the SDK does not finalize writers when a handler returns.
/// A started response that is never finalized is left to the Teams service's streaming timeout.
/// The writer is reusable: appending or sending an informative update after
/// <see cref="FinalizeResponseAsync"/> reopens the stream on the same instance and starts a new
/// streamed message. Finalizing is idempotent until the next append/informative update.
///
/// Streaming errors are surfaced per the Teams streaming error codes: the service-enforced
/// ten-minute timeout from the first informative or content chunk is handled gracefully
/// (a timed-out stream finalizes by updating the original message in place), while other
/// streaming errors propagate to the caller.
/// Plan completion metadata belongs only on the final message. A timed-out Plan completion
/// throws <see cref="TimeoutException"/> instead of using the ordinary PUT fallback.
/// The failed cycle is retired; further finalization does nothing until the next append or informative update.
/// HTTP 409 with error code PlanConflict throws <see cref="PlanConflictException"/> without retry;
/// a rejected Plan completion also retires the failed cycle.
///
/// When the writer is created from a context whose inbound activity is placed in a reply chain (thread), every chat-thread stream request, or the first channel stream request, is posted into that reply chain.
/// When the inbound activity has no conversation type, only the first request is posted into the reply chain.
/// All requests use the bot app ID and agentic identity derived from the inbound activity's recipient.
/// </remarks>
public sealed class TeamsStreamingWriter
{
    // Teams streaming API enforces a rate limit; send intermediate updates at most once per interval.
    private static readonly TimeSpan _minChunkInterval = TimeSpan.FromMilliseconds(500);

    private readonly ConversationClient _client;
    private readonly TeamsActivity _reference;
    private readonly string _conversationId;
    private readonly Uri _serviceUrl;
    private readonly BotRequestContext? _requestContext;
    private readonly ILogger _logger;
    private readonly ReplyChainPlacement? _replyChain;
    // Assigned from the server's 201 response after the first send; null until then.
    private string? _streamId;
    private int _sequence;
    private bool _finalized;
    private bool _timedOut;
    private readonly System.Text.StringBuilder _accumulated = new();
    private DateTime _lastChunkSent = DateTime.MinValue;

    // Chunks and the final share this route check so they stay in the same place: the first request, and every chat-thread request, is sent as a new message.
    // A reference without a conversation type sends only the first request through the reply chain.
    private bool UsesNewMessageRoute => _streamId is null
        || (_replyChain is { InChannel: false } && _reference.Conversation?.ConversationType is { } type && type != ConversationTypes.Channel);
    // The most recent streamed chunk's text format (set by AppendResponseAsync with a
    // MessageActivityInput carrying a TextFormat). Applied to subsequent streamed chunks and
    // used as the final message's default format unless the caller sets one explicitly.
    private TextFormat? _textFormat;

    /// <summary>Always false. Retained for compatibility.</summary>
    [Obsolete("Teams no longer supports stopping a stream. This property always returns false.")]
    public bool Cancelled => false;

    /// <summary>
    /// Whether streaming exceeded the ten-minute limit. When true, the final message is
    /// sent by updating the original streamed message in place, unless it carries Plan metadata.
    /// </summary>
    public bool TimedOut => _timedOut;

    internal TeamsStreamingWriter(ConversationClient client, TeamsActivity reference, ILogger? logger = null, TeamsStreamingWriterOptions? options = null)
    {
        _client = client;
        _reference = reference;
        _conversationId = reference.Conversation?.Id ?? throw new ArgumentException("Activity must have a Conversation with an Id.", nameof(reference));
        _serviceUrl = reference.ServiceUrl ?? throw new ArgumentException("Activity must have a ServiceUrl.", nameof(reference));
        _requestContext = BotRequestContext.FromInboundActivity(reference);
        _logger = logger ?? NullLogger.Instance;
        _replyChain = options?.ReplyChain;
    }

    /// <summary>
    /// Creates a <see cref="TeamsStreamingWriter"/> bound to the given context.
    /// This overload uses thread placement independently of the app's reply mode.
    /// In a chat it starts a thread under an eligible top-level message, or stays in the existing thread.
    /// The overload accepting <see cref="CreateStreamOptions"/> supports <see cref="StreamPlacement.MatchLevel"/> to keep the inbound level instead.
    /// In a channel the stream starts in the reply chain of the inbound message.
    /// In a channel, when the service answers HTTP 404 to the reply chain call and the reply chain id is a plain non-zero number, the first message is sent to the inbound conversation instead.
    /// An inbound activity without <c>channelData.replyChain.id</c> is not placed in a reply chain.
    /// </summary>
#pragma warning disable ExperimentalTeamsThreading // the stable overload uses the default thread placement
    public static TeamsStreamingWriter CreateFromContext<TActivity>(Context<TActivity> context) where TActivity : TeamsActivity
        => CreateFromContext(context, null);
#pragma warning restore ExperimentalTeamsThreading

    /// <summary>
    /// Creates an independent writer with per-stream placement, bound to the given context.
    /// </summary>
    /// <param name="context">The inbound activity context.</param>
    /// <param name="options">Placement options for this writer; null options or a null placement select <see cref="StreamPlacement.Thread"/>.</param>
    /// <returns>A separate writer whose sends and finalization are managed by the caller.</returns>
    /// <remarks>
    /// Placement uses the existing inbound thread eligibility rules and does not read the app's reply mode.
    /// Channels stay in the inbound message's thread; an activity without the required thread identifiers keeps its existing placement.
    /// This API is in preview and may change in the future. Diagnostic: ExperimentalTeamsThreading
    /// </remarks>
    /// <exception cref="ArgumentNullException">The context is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The supplied placement is unsupported.</exception>
    [System.Diagnostics.CodeAnalysis.Experimental("ExperimentalTeamsThreading")]
    public static TeamsStreamingWriter CreateFromContext<TActivity>(Context<TActivity> context, CreateStreamOptions? options) where TActivity : TeamsActivity
    {
        ArgumentNullException.ThrowIfNull(context);
        StreamPlacement requestedPlacement = options?.Placement ?? StreamPlacement.Thread;
        if (requestedPlacement is not (StreamPlacement.MatchLevel or StreamPlacement.Thread))
        {
            throw new ArgumentOutOfRangeException(nameof(options), requestedPlacement, "Unsupported stream placement.");
        }

        ReplyChainPlacement? placement = context.GetInboundReplyChainPlacement(useOriginAsRoot: requestedPlacement == StreamPlacement.Thread);
        return new TeamsStreamingWriter(context.TeamsBotApplication.ConversationClient, context.Activity, context.TeamsBotApplication.Logger, placement is null ? null : new TeamsStreamingWriterOptions(placement));
    }

    /// <summary>
    /// Send informative updates before appending the response (ex. "Thinking...").
    /// Optional — if omitted the first <see cref="AppendResponseAsync(string, CancellationToken)"/> call begins the stream.
    /// </summary>
    /// <param name="text">The status text to send.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
    public Task SendInformativeUpdateAsync(string text, CancellationToken cancellationToken = default)
        => SendInformativeUpdateCoreAsync(text, null, cancellationToken);

    /// <summary>
    /// Send informative updates before appending the response (ex. "Thinking..."), rendered with the given
    /// <paramref name="textFormat"/> (ex. extended markdown).
    /// </summary>
    /// <param name="text">The status text to send.</param>
    /// <param name="textFormat">Format of <paramref name="text"/> (ex. extended markdown).</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
    /// <remarks>
    /// The format applies to this informative chunk only; it does not change the format of
    /// subsequent streamed chunks or the final message.
    /// </remarks>
    public Task SendInformativeUpdateAsync(string text, TextFormat textFormat, CancellationToken cancellationToken = default)
        => SendInformativeUpdateCoreAsync(text, textFormat, cancellationToken);

    private async Task SendInformativeUpdateCoreAsync(string text, TextFormat? textFormat, CancellationToken cancellationToken)
    {
        // Sending after finalize reopens the stream on the same instance, starting a new streamed message.
        if (_finalized)
        {
            _logger.LogDebug("Reopening stream after finalize for a new informative update.");
            ResetForNextStream();
        }

        if (_lastChunkSent > DateTime.MinValue)
            throw new InvalidOperationException("Cannot send an informative update after streaming has started.");

        _sequence++;
        _logger.LogDebug("Sending informative streaming update (sequence {Sequence}).", _sequence);
        SendActivityResponse? response = await TrySendChunkAsync(BuildActivity(text, StreamTypes.Informative, textFormat), cancellationToken).ConfigureAwait(false);
        _streamId ??= response?.Id;
        _logger.LogDebug("Stream started with streamId '{StreamId}'.", _streamId);
    }

    /// <summary>
    /// Appends <paramref name="chunk"/> to the accumulated text and sends the
    /// full accumulated text as an intermediate streaming update (streamType = "streaming").
    /// </summary>
    /// <remarks>
    /// Appending after <see cref="FinalizeResponseAsync"/> reopens the stream on the same
    /// instance, starting a new streamed message.
    /// </remarks>
    public async Task AppendResponseAsync(string chunk, CancellationToken cancellationToken = default)
    {
        // Appending after finalize reopens the stream on the same instance, starting a new streamed message.
        if (_finalized)
        {
            _logger.LogDebug("Reopening stream after finalize for a new streamed message.");
            ResetForNextStream();
        }

        _accumulated.Append(chunk);

        // Once the stream has timed out, stop sending chunks; the accumulated text is sent
        // by FinalizeResponseAsync, which updates the original message in place.
        if (_timedOut)
            return;

        if (DateTime.UtcNow - _lastChunkSent < _minChunkInterval)
        {
            _logger.LogTrace("Rate-limited: skipping intermediate send (interval {Interval}ms).", _minChunkInterval.TotalMilliseconds);
            return;
        }

        _sequence++;
        _logger.LogDebug("Sending streaming chunk (sequence {Sequence}, accumulated {Length} chars).", _sequence, _accumulated.Length);
        SendActivityResponse? response = await TrySendChunkAsync(BuildActivity(_accumulated.ToString(), StreamTypes.Streaming), cancellationToken).ConfigureAwait(false);
        _streamId ??= response?.Id;

        if (_timedOut)
            return;

        _lastChunkSent = DateTime.UtcNow;
    }

    /// <summary>
    /// Appends <paramref name="chunk"/>'s <see cref="MessageActivityInput.Text"/> to the accumulated
    /// text and sends the full accumulated text as an intermediate streaming update, rendered with
    /// <paramref name="chunk"/>'s <see cref="MessageActivityInput.TextFormat"/> when set.
    /// </summary>
    /// <remarks>
    /// Only <see cref="MessageActivityInput.Text"/> and <see cref="MessageActivityInput.TextFormat"/>
    /// are honored for intermediate chunks; attachments, entities, and other properties belong on the
    /// final message passed to <see cref="FinalizeResponseAsync"/>. When <paramref name="chunk"/> carries
    /// a <see cref="MessageActivityInput.TextFormat"/>, it becomes the format of this and subsequent
    /// streamed chunks (last-wins) and the final message's default format.
    /// </remarks>
    public Task AppendResponseAsync(MessageActivityInput chunk, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if (_finalized)
            ResetForNextStream();
        if (chunk.TextFormat is not null)
            _textFormat = chunk.TextFormat;
        return AppendResponseAsync(chunk.Text ?? string.Empty, cancellationToken);
    }

    /// <summary>
    /// Sends the final streaming activity and marks the stream complete.
    /// </summary>
    /// <param name="final">
    /// The final message activity. If <c>null</c>, a plain <see cref="MessageActivity"/> is built
    /// from the accumulated streamed text. If non-null, the caller-supplied activity is copied;
    /// when its <see cref="MessageActivity.Text"/> is <c>null</c>, the accumulated text is filled in
    /// (pass <c>""</c> explicitly to send an attachment-only reply).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <remarks>
    /// Finalizing is idempotent until the next append or informative update reopens the stream.
    /// If streaming exceeded the ten-minute limit, the final content updates the original
    /// streamed message in place instead of sending a new streamed chunk. Plan completion
    /// requires a POST and throws <see cref="TimeoutException"/> in that case, retiring the failed
    /// cycle so later finalization calls do nothing until the next append or informative update.
    /// A Plan completion rejected with <see cref="PlanConflictException"/> also retires the cycle before rethrowing.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown if the final activity has neither text nor attachments.
    /// </exception>
    public async Task FinalizeResponseAsync(MessageActivityInput? final = null, CancellationToken cancellationToken = default)
    {
        // Finalizing is idempotent until the next append/informative reopens the stream.
        if (_finalized)
            return;

        bool hasPlan = final?.Entities?.Any(entity => entity.Type == "planInfo") == true;
        final = final?.Copy() ?? new MessageActivityInput();
        final.Text ??= _accumulated.ToString();
        // Same format that was applied to the intermediate typing chunks, unless the caller
        // set a different one explicitly on the final activity.
        final.TextFormat ??= _textFormat;
        final.ReplyToId ??= _reference.Id;

        if (string.IsNullOrEmpty(final.Text) && (final.Attachments == null || final.Attachments.Count == 0))
            throw new InvalidOperationException(
                "Cannot finalize with no content. Stream text via AppendResponseAsync, or provide attachments on the final MessageActivity.");

        // Streaming already tripped the ten-minute limit; update the original message in place.
        if (_timedOut)
        {
            await SendFinalInPlaceAsync(final, cancellationToken).ConfigureAwait(false);
            _finalized = true;
            _logger.LogDebug("Stream finalized in place after timeout (streamId '{StreamId}').", _streamId);
            return;
        }

        StreamInfoEntity streamInfo = new() { StreamType = StreamTypes.Final };
        if (_streamId != null) streamInfo.StreamId = _streamId;

        MessageActivityInput activity = final.AddEntity(streamInfo);

        _logger.LogDebug("Finalizing stream (streamId '{StreamId}', {Length} chars, {Sequences} sequences).",
            _streamId, final.Text?.Length ?? 0, _sequence);

        try
        {
            if (UsesNewMessageRoute)
            {
                await SendNewMessageAsync(activity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _client.SendActivityAsync(_conversationId, activity, _serviceUrl, requestContext: _requestContext, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (PlanConflictException) when (hasPlan)
        {
            ResetForNextStream();
            _finalized = true;
            throw;
        }
        catch (HttpRequestException ex)
        {
            if (TryHandleStreamTimeout(ex))
            {
                // Update the original message with the buffered content, without stream markers.
                await SendFinalInPlaceAsync(final, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw;
            }
        }

        _finalized = true;
        _logger.LogDebug("Stream finalized (streamId '{StreamId}').", _streamId);
    }

    /// <summary>
    /// Sends a streaming chunk, recording a service timeout for finalization.
    /// Other errors propagate.
    /// Every chat-thread stream request, or the first channel stream request, goes through the reply chain (thread) when the writer has a placement.
    /// </summary>
    private async Task<SendActivityResponse?> TrySendChunkAsync(TeamsActivityInput activity, CancellationToken cancellationToken)
    {
        try
        {
            if (UsesNewMessageRoute)
            {
                return await SendNewMessageAsync(activity, cancellationToken).ConfigureAwait(false);
            }

            return await _client.SendActivityAsync(_conversationId, activity, _serviceUrl, requestContext: _requestContext, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            if (TryHandleStreamTimeout(ex))
            {
                _logger.LogDebug("Chunk send stopped: stream timed out (streamId '{StreamId}').", _streamId);
                return null; // FinalizeResponseAsync updates the message in place.
            }

            throw;
        }
    }

    /// <summary>
    /// Records a service-reported streaming timeout so callers can stop the send loop.
    /// Other failures return false so callers can rethrow the original exception.
    /// See https://learn.microsoft.com/en-us/microsoftteams/platform/bots/streaming-ux?pivots=teams-sdk-csharp#response-codes.
    /// </summary>
    private bool TryHandleStreamTimeout(HttpRequestException ex)
    {
        string message = ex.Message ?? string.Empty;

        if (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            if (message.Contains("exceeded streaming time", StringComparison.OrdinalIgnoreCase))
            {
                _timedOut = true;
                _logger.LogWarning("The bot failed to complete streaming within the ten-minute limit (streamId '{StreamId}').", _streamId);
                return true;
            }

            if (message.Contains("not allowed", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("The streaming API isn't allowed for the user or bot (streamId '{StreamId}').", _streamId);
                return false;
            }

            _logger.LogWarning("Teams returned a streaming error (streamId '{StreamId}'): {Message}", _streamId, message);
            return false;
        }

        return false;
    }

    /// <summary>
    /// Sends the buffered content as a plain final message by updating the original streamed
    /// message in place. Drops the <c>streaminfo</c> entity and stream channel data so the
    /// send routes through the update path (reusing the streamId) instead of creating a
    /// duplicate streamed chunk.
    /// </summary>
    private async Task SendFinalInPlaceAsync(MessageActivityInput final, CancellationToken cancellationToken)
    {
        if (final.Entities?.Any(entity => entity.Type == "planInfo") == true)
        {
            ResetForNextStream();
            // Retire the failed cycle while retaining its timeout status until reuse.
            _timedOut = true;
            _finalized = true;
            throw new TimeoutException(
                "The stream timed out before the Plan could be completed. Plan completion requires a POST, "
                + "so the existing streamed message cannot be finalized using the PUT update fallback. "
                + "Send a separate Plan.CompleteAsync message using the original Plan binding.");
        }

        // Drop streaming markers so Teams treats this as a normal message edit.
        final.Entities?.RemoveAll(e => e is StreamInfoEntity);
        if (final.ChannelData is { } channelData)
        {
            channelData.StreamId = null;
            channelData.StreamType = null;
            channelData.StreamSequence = null;
        }

        MessageActivityInput activity = final;

        if (_streamId != null)
        {
            _logger.LogDebug("Updating original streamed message in place after timeout (streamId '{StreamId}').", _streamId);
            await _client.UpdateActivityAsync(_conversationId, _streamId, activity, _serviceUrl, requestContext: _requestContext, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // No streamed message exists yet; send the buffered content as a normal message.
            await SendNewMessageAsync(activity, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends stream requests, including content updates and final messages.
    /// It goes through the reply chain (thread) when the writer has a placement, and to the conversation otherwise.
    /// In a channel, when the service answers HTTP 404 and the reply chain id is a plain non-zero number, it is sent to the conversation instead, once.
    /// Any other failure propagates.
    /// </summary>
    private Task<SendActivityResponse?> SendNewMessageAsync(TeamsActivityInput activity, CancellationToken cancellationToken)
    {
        if (_replyChain is not { } placement)
        {
            return _client.SendActivityAsync(_conversationId, activity, _serviceUrl, requestContext: _requestContext, cancellationToken: cancellationToken);
        }

        Func<Task<SendActivityResponse?>>? fallback = placement.InChannel && ReplyChainFallback.IsPlainNonZeroNumber(placement.ReplyChainId)
            ? () => _client.SendActivityAsync(_conversationId, activity, _serviceUrl, requestContext: _requestContext, cancellationToken: cancellationToken)
            : null;

#pragma warning disable ExperimentalTeamsThreading // a streamed message starts in the reply chain of the inbound message
        return ReplyChainFallback.SendAsync(
            () => _client.SendReplyChainActivityAsync(placement.ChatOrChannelId, placement.ReplyChainId, activity, _serviceUrl, requestContext: _requestContext, cancellationToken: cancellationToken),
            fallback);
#pragma warning restore ExperimentalTeamsThreading
    }

    /// <summary>
    /// Prepares the writer to start a new stream cycle after finalize.
    /// </summary>
    private void ResetForNextStream()
    {
        _streamId = null;
        _sequence = 0;
        _finalized = false;
        _timedOut = false;
        _accumulated.Clear();
        _lastChunkSent = DateTime.MinValue;
        _textFormat = null;
    }

    private StreamingActivityInput BuildActivity(string text, StreamType streamType, TextFormat? textFormatOverride = null)
    {
        StreamingActivityInputBuilder builder = StreamingActivityInput.CreateBuilder()
            .WithText(text)
            .WithStreamInfo(streamType, _streamId, _sequence);

        TextFormat? textFormat = textFormatOverride ?? _textFormat;
        if (textFormat is not null)
            builder = builder.WithTextFormat(textFormat);

        StreamingActivityInput activity = builder.Build();
        activity.ReplyToId = _reference.Id;
        return activity;
    }
}
