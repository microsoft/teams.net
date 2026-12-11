// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Teams.Apps;

/// <summary>
/// Options for creating an independent stream from the activity context.
/// </summary>
/// <remarks>
/// This API is in preview and may change in the future. Diagnostic: ExperimentalTeamsThreading
/// </remarks>
[System.Diagnostics.CodeAnalysis.Experimental("ExperimentalTeamsThreading")]
public sealed class CreateStreamOptions
{
    /// <summary>
    /// The stream's placement.
    /// When null, <see cref="StreamPlacement.Thread"/> is used.
    /// This does not read the app's reply mode or change other streams.
    /// </summary>
    public StreamPlacement? Placement { get; init; }
}
