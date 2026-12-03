// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Globalization;
using System.Text.Json;

namespace Microsoft.Teams.Apps.Files;

/// <summary>
/// What a download URL's <c>tempauth</c> parameter says about its expiry.
/// </summary>
internal enum UrlExpiry
{
    /// <summary>The URL's expiry has passed: it is now or earlier, by the bot's clock.</summary>
    Expired,

    /// <summary>The URL's expiry is still in the future, by the bot's clock.</summary>
    Fresh,

    /// <summary>The URL has no <c>tempauth</c> parameter, or its expiry can't be read.</summary>
    Unknown,
}

/// <summary>
/// Reads a download URL's expiry from its <c>tempauth</c> query parameter.
/// </summary>
internal static class DownloadUrlExpiry
{
    /// <summary>The query parameter that makes a download URL pre-authorized, matched in any case.</summary>
    private const string PreAuthorizedGrantParameter = "tempauth";

    /// <summary>Read a download URL's expiry by the bot's clock, now.</summary>
    internal static UrlExpiry ExpiryOf(Uri url) => ExpiryOf(url, DateTimeOffset.UtcNow);

    /// <summary>
    /// Read a download URL's expiry, by the bot's clock.
    /// <para>Only called after SharePoint refused the URL, to tell an expired URL from a refused one. Never before sending, because the bot's clock and SharePoint's can differ. Anything unexpected reads as <see cref="UrlExpiry.Unknown"/>, and the URL is reported as expired only when its expiry is known.</para>
    /// </summary>
    internal static UrlExpiry ExpiryOf(Uri url, DateTimeOffset now)
    {
        string? value = GrantParameterOf(url);

        if (value is null || ExpOf(value) is not { } exp)
        {
            return UrlExpiry.Unknown;
        }

        return exp * 1000 > now.ToUnixTimeMilliseconds() ? UrlExpiry.Fresh : UrlExpiry.Expired;
    }

    /// <summary>
    /// The value of the URL's first <see cref="PreAuthorizedGrantParameter"/>, in any case, or <c>null</c> when it has none.
    /// </summary>
    private static string? GrantParameterOf(Uri url)
    {
        string query = url.Query.StartsWith('?') ? url.Query[1..] : url.Query;

        foreach (string pair in query.Split('&'))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            string key = FormDecode(equals < 0 ? pair : pair[..equals]);

            if (string.Equals(key, PreAuthorizedGrantParameter, StringComparison.OrdinalIgnoreCase))
            {
                return equals < 0 ? string.Empty : FormDecode(pair[(equals + 1)..]);
            }
        }

        return null;
    }

    /// <summary>Decode a query component as a form does: a <c>+</c> is a space, then percent-escapes are decoded.</summary>
    private static string FormDecode(string component) => Uri.UnescapeDataString(component.Replace('+', ' '));

    /// <summary>
    /// The <c>exp</c> claim of a <c>tempauth</c> value, in seconds, or <c>null</c> when it can't be read.
    /// <para>Reads <c>exp</c> from the first dot-separated segment that decodes to a JSON object with an <c>exp</c> claim. Anything unexpected reads as <see cref="UrlExpiry.Unknown"/>.</para>
    /// </summary>
    private static double? ExpOf(string value)
    {
        // Query parsing turns a `+` into a space, so it's put back before decoding.
        foreach (string segment in value.Replace(' ', '+').Split('.'))
        {
            try
            {
                // Accepts both base64 alphabets and missing padding.
                using JsonDocument claims = JsonDocument.Parse(FileDownloader.DecodeBase64Url(segment));
                JsonElement root = claims.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (root.TryGetProperty("exp", out JsonElement exp))
                {
                    return ClaimSeconds(exp);
                }
            }
            catch (FormatException)
            {
                // Not a base64 segment.
            }
            catch (JsonException)
            {
                // Not a JSON segment.
            }
            catch (InvalidOperationException)
            {
                // The `exp` is a string that isn't valid text, such as invalid UTF-8 or a lone surrogate, so it can't be read.
                return null;
            }
        }

        return null;
    }

    /// <summary>A claim time in seconds, from a finite number or a digit-only string.</summary>
    private static double? ClaimSeconds(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double seconds) && double.IsFinite(seconds))
        {
            return seconds;
        }

        // ASCII digits only. A sign, a decimal point or any other digit isn't a claim time.
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text.All(char.IsAsciiDigit))
        {
            // Too many digits parse as infinity, which isn't a time either.
            double parsed = double.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
            return double.IsFinite(parsed) ? parsed : null;
        }

        return null;
    }
}
