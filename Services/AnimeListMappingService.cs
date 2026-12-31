// <copyright file="AnimeListMappingService.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin.Services;

using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

/// <summary>
/// Downloads and caches the shared Anime-Lists mapping document.
/// </summary>
internal sealed partial class AnimeListMappingService
{
    private static readonly Uri MappingUrl = new("https://raw.githubusercontent.com/Anime-Lists/anime-lists/master/anime-list.xml");
    private static readonly SemaphoreSlim RefreshLock = new(1, 1);
    private static CacheEntry? cache;

    private readonly IHttpClientFactory httpClientFactory;
    private readonly ILogger<AnimeListMappingService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeListMappingService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger for refresh failures.</param>
    internal AnimeListMappingService(IHttpClientFactory httpClientFactory, ILogger<AnimeListMappingService> logger)
    {
        this.httpClientFactory = httpClientFactory;
        this.logger = logger;
    }

    /// <summary>
    /// Gets the current mapping and retains the cached mapping if a refresh fails.
    /// </summary>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The most recent mapping, if available.</returns>
    internal async Task<AnimeListMapping?> GetMappingAsync(CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref cache);
        if (current != null && current.RefreshAfter > DateTime.UtcNow)
        {
            return current.Mapping;
        }

        await RefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = cache;
            if (current != null && current.RefreshAfter > DateTime.UtcNow)
            {
                return current.Mapping;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var client = this.httpClientFactory.CreateClient();
                using var response = await client.GetAsync(MappingUrl, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    Async = true,
                    MaxCharactersInDocument = 16 * 1024 * 1024,
                });

                var document = await XDocument.LoadAsync(reader, LoadOptions.None, timeout.Token).ConfigureAwait(false);
                if (document.Root?.Name != "anime-list" || document.Root.Element("anime") == null)
                {
                    throw new XmlException("Anime-Lists returned an invalid mapping document.");
                }

                current = new CacheEntry(new AnimeListMapping(document), DateTime.UtcNow.AddDays(7));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or XmlException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                this.LogRefreshFailure(ex);
                current = new CacheEntry(current?.Mapping, DateTime.UtcNow.AddMinutes(5));
            }

            Volatile.Write(ref cache, current);
            return current.Mapping;
        }
        finally
        {
            RefreshLock.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh the Anime-Lists episode mappings")]
    private partial void LogRefreshFailure(Exception exception);

    private sealed record CacheEntry(AnimeListMapping? Mapping, DateTime RefreshAfter);
}
