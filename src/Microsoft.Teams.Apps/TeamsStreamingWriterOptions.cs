// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Teams.Apps;

/// <summary>
/// Options for creating a <see cref="TeamsStreamingWriter"/>.
/// </summary>
/// <param name="ReplyChain">When set, every chat-thread stream request, or the first channel stream request, is posted into this reply chain (thread).</param>
internal sealed record TeamsStreamingWriterOptions(ReplyChainPlacement? ReplyChain = null);
