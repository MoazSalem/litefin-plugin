// <copyright file="AnimeListMapping.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin.Services;

using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

/// <summary>
/// Resolves TVDB aired-order episodes to regular AniDB episode numbers.
/// </summary>
internal sealed class AnimeListMapping
{
    private readonly ILookup<string, XElement> entriesByTvdbId;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeListMapping"/> class.
    /// </summary>
    /// <param name="document">The Anime-Lists mapping document.</param>
    internal AnimeListMapping(XDocument document)
    {
        this.entriesByTvdbId = document.Root!.Elements("anime")
            .ToLookup(entry => (string?)entry.Attribute("tvdbid") ?? string.Empty, StringComparer.Ordinal);
    }

    /// <summary>
    /// Selects the episode numbering rule for a Jellyfin series.
    /// </summary>
    /// <param name="series">The series whose episodes are being classified.</param>
    /// <param name="mapping">The current Anime-Lists mapping, if available.</param>
    /// <returns>A function that resolves an episode number or returns null when it is unknown.</returns>
    internal static Func<Episode, int?> ForSeries(Series series, AnimeListMapping? mapping)
    {
        var order = series.DisplayOrder;
        if (string.Equals(order, "absolute", StringComparison.OrdinalIgnoreCase))
        {
            return episode => episode.ParentIndexNumber is null or > 0 && episode.IndexNumber is > 0
                ? episode.IndexNumber
                : null;
        }

        if (!UsesAiredOrder(series))
        {
            return _ => null;
        }

        if (!series.TryGetProviderId(MetadataProvider.Tvdb, out var tvdbId))
        {
            return ResolveFirstSeason;
        }

        if (mapping == null)
        {
            return _ => null;
        }

        // Entries assigned to season zero represent specials or films. Multiple regular
        // AniDB entries can each restart at episode 1, so their numbers cannot be joined
        // safely to a single AnimeFillerList show.
        var entries = mapping.entriesByTvdbId[tvdbId]
            .Where(entry => (string?)entry.Attribute("defaulttvdbseason") != "0")
            .Take(2)
            .ToArray();

        return entries.Length switch
        {
            0 => ResolveFirstSeason,
            1 => BuildResolver(entries[0]),
            _ => _ => null,
        };
    }

    /// <summary>
    /// Checks whether the series uses the default aired order.
    /// </summary>
    /// <param name="series">The Jellyfin series.</param>
    /// <returns>Whether the series uses aired order.</returns>
    internal static bool UsesAiredOrder(Series series)
    {
        return string.IsNullOrEmpty(series.DisplayOrder)
            || string.Equals(series.DisplayOrder, "aired", StringComparison.OrdinalIgnoreCase)
            || string.Equals(series.DisplayOrder, "official", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves episodes eligible for a direct first-season lookup.
    /// </summary>
    /// <param name="episode">The Jellyfin episode.</param>
    /// <returns>The episode number, if it belongs to the first season.</returns>
    internal static int? ResolveFirstSeason(Episode episode)
    {
        return episode.ParentIndexNumber is null or 1 && episode.IndexNumber is > 0 ? episode.IndexNumber : null;
    }

    private static Func<Episode, int?> BuildResolver(XElement entry)
    {
        var defaultSeason = ReadNumber(entry, "defaulttvdbseason");
        var defaultOffset = ReadNumber(entry, "episodeoffset") ?? 0;
        var mappings = entry.Elements("mapping-list").Elements("mapping")
            .Where(row => row.Attribute("tvdbseason") != null)
            .ToArray();

        var explicitMappings = mappings.SelectMany(row => row.Value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('-', 2))
            .Where(pair => pair.Length == 2)
            .Select(pair => new EpisodeMapping(
                ReadNumber(row, "anidbseason"),
                ParseNumber(pair[0]),
                ReadNumber(row, "tvdbseason"),
                pair[1].Split('+').Select(ParseNumber).ToArray()))
            .Where(row => row.AnidbNumber.HasValue && Array.TrueForAll(row.TvdbNumbers, number => number.HasValue)))
            .ToArray();

        var ranges = mappings
            .Select(row => new EpisodeRange(
                ReadNumber(row, "anidbseason"),
                ReadNumber(row, "start"),
                ReadNumber(row, "end"),
                ReadNumber(row, "tvdbseason"),
                ReadNumber(row, "offset") ?? 0))
            .ToArray();

        return episode =>
        {
            if (episode.IndexNumber is not > 0 || episode.ParentIndexNumber is <= 0)
            {
                return null;
            }

            var tvdbSeason = episode.ParentIndexNumber ?? 1;
            var tvdbNumber = episode.IndexNumber.Value;
            var explicitMatches = explicitMappings
                .Where(row => row.TvdbSeason == tvdbSeason && row.TvdbNumbers.Contains(tvdbNumber))
                .Take(2)
                .ToArray();
            if (explicitMatches.Length != 0)
            {
                return explicitMatches is [{ AnidbSeason: 1, TvdbNumbers.Length: 1 } match] ? match.AnidbNumber : null;
            }

            var rangeMatches = ranges
                .Where(range => range.TvdbSeason == tvdbSeason && range.Contains(tvdbNumber - range.Offset))
                .Where(range => !explicitMappings.Any(row =>
                    row.AnidbSeason == range.AnidbSeason && row.AnidbNumber == tvdbNumber - range.Offset))
                .Take(2)
                .ToArray();
            if (rangeMatches.Length != 0)
            {
                return rangeMatches is [{ AnidbSeason: 1 } range] ? tvdbNumber - range.Offset : null;
            }

            var defaultNumber = tvdbNumber - defaultOffset;
            return defaultNumber > 0 && defaultSeason == tvdbSeason
                && !explicitMappings.Any(row => row.AnidbSeason == 1 && row.AnidbNumber == defaultNumber)
                && !ranges.Any(range => range.AnidbSeason == 1 && range.Contains(defaultNumber))
                ? defaultNumber
                : null;
        };
    }

    private static int? ReadNumber(XElement element, string attribute)
    {
        return ParseNumber((string?)element.Attribute(attribute));
    }

    private static int? ParseNumber(string? value)
    {
        return int.TryParse(value, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private sealed record EpisodeMapping(int? AnidbSeason, int? AnidbNumber, int? TvdbSeason, int?[] TvdbNumbers);

    private sealed record EpisodeRange(int? AnidbSeason, int? Start, int? End, int? TvdbSeason, int Offset)
    {
        internal bool Contains(int number) => number >= this.Start && number <= this.End;
    }
}
