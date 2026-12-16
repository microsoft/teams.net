// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http.Headers;
using Microsoft.Teams.Apps.Files;

namespace Microsoft.Teams.Apps.UnitTests.Files;

public class FileRedirectHandlerTests
{
    /// <summary>Answers each request with the next scripted response and records what was sent.</summary>
    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Url, AuthenticationHeaderValue? Authorization)> Sent { get; } = [];

        public List<string[]> Prefers { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!, request.Headers.Authorization));
            Prefers.Add(request.Headers.TryGetValues("Prefer", out IEnumerable<string>? prefer) ? [.. prefer] : []);
            HttpResponseMessage response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private static async Task<HttpResponseMessage> SendAsync(ScriptedHandler inner, string url)
    {
        using HttpMessageInvoker invoker = new(new FileRedirectHandler { InnerHandler = inner });
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-credential");
        return await invoker.SendAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task RefusesAnHttpsToHttpRedirect_BeforeSendingIt()
    {
        ScriptedHandler inner = new(_ => Redirect("http://storage.example/blob"));

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(inner, "https://smba.trafficmanager.net/amer/v3/attachments/a1/views/original"));

        Assert.Equal("cannot download file: a redirect destination must use https, got 'http://storage.example'. The file's bytes would cross that hop in the clear.", ex.Message);
        Assert.Single(inner.Sent);
    }

    [Fact]
    public async Task KeepsAuthorizationOnARelativeRedirect_ToTheSameOrigin()
    {
        ScriptedHandler inner = new(r => r.RequestUri!.AbsolutePath == "/next" ? new HttpResponseMessage(HttpStatusCode.OK) : Redirect("/next"));

        using HttpResponseMessage response = await SendAsync(inner, "https://smba.trafficmanager.net/start");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Uri("https://smba.trafficmanager.net/next"), inner.Sent[1].Url);
        Assert.Equal("test-credential", inner.Sent[1].Authorization?.Parameter);
    }

    [Fact]
    public async Task KeepsOtherHeaders_SuchAsPrefer_OnARedirectToAnotherHost()
    {
        ScriptedHandler inner = new(r => r.RequestUri!.Host == "graph.microsoft.com"
            ? Redirect("https://contoso.sharepoint.com/download")
            : new HttpResponseMessage(HttpStatusCode.OK));
        using HttpMessageInvoker invoker = new(new FileRedirectHandler { InnerHandler = inner });
        using HttpRequestMessage request = new(HttpMethod.Get, "https://graph.microsoft.com/v1.0/shares/u!x/driveItem/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-credential");
        request.Headers.TryAddWithoutValidation("Prefer", "useGraphUrl");

        using HttpResponseMessage response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Sent.Count);
        Assert.Null(inner.Sent[1].Authorization);
        Assert.Equal(["useGraphUrl"], inner.Prefers[1]);
    }

    [Fact]
    public async Task KeepsAuthorizationAndPrefer_OnARedirectToAnotherGraphUrl()
    {
        ScriptedHandler inner = new(r => r.RequestUri!.AbsolutePath.Contains("/shares/", StringComparison.Ordinal)
            ? Redirect("https://graph.microsoft.com/v1.0/drives/d/items/i/content")
            : new HttpResponseMessage(HttpStatusCode.OK));
        using HttpMessageInvoker invoker = new(new FileRedirectHandler { InnerHandler = inner });
        using HttpRequestMessage request = new(HttpMethod.Get, "https://graph.microsoft.com/v1.0/shares/u!x/driveItem/content");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-credential");
        request.Headers.TryAddWithoutValidation("Prefer", "useGraphUrl");

        using HttpResponseMessage response = await invoker.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Sent.Count);
        Assert.Equal(new Uri("https://graph.microsoft.com/v1.0/drives/d/items/i/content"), inner.Sent[1].Url);
        Assert.Equal("test-credential", inner.Sent[1].Authorization?.Parameter);
        Assert.Equal(["useGraphUrl"], inner.Prefers[1]);
    }

    [Fact]
    public async Task DropsAuthorizationForGood_OnceAHopLeavesTheOrigin()
    {
        ScriptedHandler inner = new(r => r.RequestUri!.AbsolutePath switch
        {
            "/start" => Redirect("https://storage.example/away"),
            "/away" => Redirect("https://smba.trafficmanager.net/back"),
            _ => new HttpResponseMessage(HttpStatusCode.OK),
        });

        using HttpResponseMessage response = await SendAsync(inner, "https://smba.trafficmanager.net/start");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, inner.Sent.Count);
        Assert.Null(inner.Sent[1].Authorization);
        Assert.Null(inner.Sent[2].Authorization);
    }

    [Fact]
    public async Task StopsFollowingAfterTheRedirectLimit()
    {
        ScriptedHandler inner = new(_ => Redirect("https://smba.trafficmanager.net/again"));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(inner, "https://smba.trafficmanager.net/start"));

        Assert.Equal("cannot download file: too many redirects", ex.Message);
        Assert.Equal(FileRedirectHandler.MaxRedirects + 1, inner.Sent.Count);
    }
}
