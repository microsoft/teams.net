// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Teams.Apps.UnitTests.Files;

/// <summary>
/// Stand-in <c>tempauth</c> values for tests, whose claims carry only <c>exp</c>. Never a real token.
/// </summary>
internal static class PreAuthorizedGrants
{
    /// <summary>
    /// Claims <c>{"exp":"1700000000"}</c>, which expired in 2023.
    /// </summary>
    internal const string Expired = "x.eyJleHAiOiIxNzAwMDAwMDAwIn0.x";
}