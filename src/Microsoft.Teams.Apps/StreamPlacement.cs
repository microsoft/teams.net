// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Teams.Apps;

/// <summary>
/// Where a context-created stream is placed.
/// </summary>
/// <remarks>
/// Both values stay in the inbound message's thread in a channel.
/// This API is in preview and may change in the future. Diagnostic: ExperimentalTeamsThreading
/// </remarks>
[System.Diagnostics.CodeAnalysis.Experimental("ExperimentalTeamsThreading")]
public enum StreamPlacement
{
    /// <summary>
    /// The stream starts a thread under an eligible top-level chat message or stays in the existing thread.
    /// </summary>
    Thread,

    /// <summary>
    /// The stream stays at the inbound chat message's level, either top level or the existing thread.
    /// </summary>
    MatchLevel,
}
