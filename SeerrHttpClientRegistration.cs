// <copyright file="SeerrHttpClientRegistration.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin;

using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the HTTP client for Seerr connections that use custom headers.
/// </summary>
public sealed class SeerrHttpClientRegistration : IPluginServiceRegistrator
{
    /// <summary>
    /// The name of the client used for requests with custom Seerr headers.
    /// </summary>
    internal const string ClientName = "Litefin.Seerr.CustomHeaders";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        var version = typeof(Plugin).Assembly.GetName().Version;
        serviceCollection.AddHttpClient(ClientName, client => client.DefaultRequestHeaders.UserAgent.ParseAdd($"Litefin/{version}"))
            .AddHttpMessageHandler(() => new SeerrRedirectHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                // Keep proxy credentials on the explicitly configured URL.
                AllowAutoRedirect = false,
                UseCookies = false,
            })
            .RemoveAllLoggers();
    }

    private sealed class SeerrRedirectHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

            // Only replay reads within the original scheme, host and port.
            for (var hop = 0; hop < 3 && request.Method == HttpMethod.Get; hop++)
            {
                var current = request.RequestUri!;
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                    || response.Headers.Location is not { } location
                    || !System.Uri.TryCreate(current, location, out var target)
                    || target.Scheme != current.Scheme || target.IdnHost != current.IdnHost || target.Port != current.Port
                    || target.UserInfo.Length != 0 || target == current)
                {
                    break;
                }

                response.Dispose();
                request.RequestUri = target;
                response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            return response;
        }
    }
}
