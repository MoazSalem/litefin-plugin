// <copyright file="SeerrCustomHeadersTests.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin.Tests;

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Litefin.Plugin.Controllers;
using Litefin.Plugin.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public class SeerrCustomHeadersTests
{
    [Theory]
    [InlineData("/api/v1/status/", true)]
    [InlineData("https://example.cloudflareaccess.com/login", false)]
    [InlineData("http://seerr.example.test/api/v1/status", false)]
    [InlineData("https://seerr.example.test:8443/api/v1/status", false)]
    public async Task PingKeepsCredentialsOnTheConfiguredOrigin(string destination, bool followsRedirect)
    {
        var services = new ServiceCollection();
        new SeerrHttpClientRegistration().RegisterServices(services, null!);
        var calls = 0;
        services.AddHttpClient(SeerrHttpClientRegistration.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new TestHandler(request =>
            {
                Assert.NotEmpty(request.Headers.UserAgent);
                Assert.Equal("secret", request.Headers.GetValues("CF-Access-Client-Secret").Single());
                if (++calls == 1)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.PermanentRedirect);
                    redirect.Headers.Location = new Uri(destination, UriKind.RelativeOrAbsolute);
                    return redirect;
                }

                Assert.Equal("https://seerr.example.test/api/v1/status/", request.RequestUri!.AbsoluteUri);
                return JsonResponse("{}");
            }));
        using var provider = services.BuildServiceProvider();
        var controller = new SeerrController(provider.GetRequiredService<IHttpClientFactory>(), NullLogger<SeerrController>.Instance);
        var result = await controller.PingServer(
            new SeerrServerTestRequest
            {
                SeerrUrl = "https://seerr.example.test",
                SeerrCustomHeaders = [new() { Name = "CF-Access-Client-Secret", Value = "secret" }],
            },
            CancellationToken.None);

        Assert.Equal(followsRedirect ? 2 : 1, calls);
        Assert.Equal(followsRedirect, GetResultFlag(result, "reachable"));
    }

    [Fact]
    public async Task ConnectionTestSendsProxyCredentialsAndSeerrApiKey()
    {
        var controller = CreateController(request =>
        {
            Assert.Equal("/api/v1/auth/me", request.RequestUri!.AbsolutePath);
            Assert.Equal("client-id", request.Headers.GetValues("CF-Access-Client-Id").Single());
            Assert.Equal("client-secret", request.Headers.GetValues("CF-Access-Client-Secret").Single());
            Assert.Equal("api-key", request.Headers.GetValues("X-Api-Key").Single());
            Assert.False(request.Headers.Contains("X-Disabled"));
            return JsonResponse("{}");
        });

        var result = await controller.TestConnection(
            new SeerrConnectionTestRequest
            {
                SeerrUrl = "https://seerr.example.test",
                SeerrApiKey = "api-key",
                SeerrCustomHeaders =
                [
                    new() { Name = " CF-Access-Client-Id ", Value = " client-id " },
                    new() { Name = "CF-Access-Client-Secret", Value = "client-secret" },
                    new() { Name = "X-Api-Key", Value = "ignored" },
                    new() { Name = "X-Disabled", Value = "ignored", Enabled = false },
                ],
            },
            CancellationToken.None);

        Assert.True(GetResultFlag(result, "available"));
    }

    [Fact]
    public async Task QuickConnectSendsProxyHeadersDuringCsrfProbeAndPost()
    {
        var controller = CreateController(request =>
        {
            Assert.Equal("proxy-token", request.Headers.GetValues("P-Access-Token").Single());

            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/v1/status", request.RequestUri!.AbsolutePath);
                var status = JsonResponse("{}");
                status.Headers.TryAddWithoutValidation("Set-Cookie", ["_csrf=csrf-secret; Path=/", "XSRF-TOKEN=csrf-token; Path=/"]);
                return status;
            }

            Assert.Equal("/api/v1/auth/jellyfin/quickconnect/initiate", request.RequestUri!.AbsolutePath);
            Assert.Equal("csrf-token", request.Headers.GetValues("X-CSRF-Token").Single());
            Assert.Contains("_csrf=csrf-secret", request.Headers.GetValues("Cookie").Single());
            return JsonResponse("""{"code":"123456","secret":"quick-connect-secret"}""");
        });

        var result = await controller.InitiateQuickConnect(
            new SeerrQuickConnectInitiateRequest
            {
                SeerrUrl = "https://quick-connect.example.test",
                SeerrCustomHeaders = [new() { Name = "P-Access-Token", Value = "proxy-token" }],
            },
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result.Result);
    }

    [Fact]
    public async Task PingRejectsAnHtmlSignInPage()
    {
        var controller = CreateController(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html"),
            },
            expectedClientName: string.Empty);

        var result = await controller.PingServer(
            new SeerrServerTestRequest { SeerrUrl = "http://seerr.example.test" },
            CancellationToken.None);

        Assert.False(GetResultFlag(result, "reachable"));
    }

    private static SeerrController CreateController(
        Func<HttpRequestMessage, HttpResponseMessage> send,
        string expectedClientName = SeerrHttpClientRegistration.ClientName)
        => new(new TestHttpClientFactory(send, expectedClientName), NullLogger<SeerrController>.Instance);

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static bool GetResultFlag(ActionResult<object> result, string name)
    {
        var payload = Assert.IsType<OkObjectResult>(result.Result).Value!;
        return Assert.IsType<bool>(payload.GetType().GetProperty(name)!.GetValue(payload));
    }

    private sealed class TestHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> send, string expectedClientName)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(expectedClientName, name);
            return new HttpClient(new TestHandler(send));
        }
    }

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
