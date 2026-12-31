// <copyright file="SeerrHttpClientRegistration.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin;

using System.Net.Http;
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
        serviceCollection.AddHttpClient(ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                // Keep proxy credentials on the explicitly configured URL.
                AllowAutoRedirect = false,
                UseCookies = false,
            })
            .RemoveAllLoggers();
    }
}
