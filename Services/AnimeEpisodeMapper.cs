// <copyright file="AnimeEpisodeMapper.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

#pragma warning disable CA1308 // Normalize strings to uppercase - standard language codes are lowercase

namespace Litefin.Plugin.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Litefin.Plugin.Models;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

/// <summary>
/// Maps Jellyfin library episodes to canonical anime markers and resolves audio stream categories.
/// Supports explicit absolute numbering and provider episode mappings.
/// </summary>
public static class AnimeEpisodeMapper
{
    /// <summary>
    /// Processes a collection of Jellyfin episodes against parsed show markers.
    /// Determines canon kind, recap flag, and audio classification for each episode and season.
    /// </summary>
    /// <param name="episodes">Collection of episodes belonging to the series.</param>
    /// <param name="showData">Parsed canonical markers from the reference provider, or null.</param>
    /// <param name="getStreams">Optional provider delegate to resolve media streams from the media source manager.</param>
    /// <returns>Pair containing mapped episode verdicts and season verdicts.</returns>
    public static (Dictionary<string, EpisodeVerdict> Episodes, Dictionary<string, SeasonVerdict> Seasons) MapEpisodes(
        IReadOnlyList<Episode> episodes,
        CachedShowData? showData,
        Func<Episode, IReadOnlyList<MediaStream>?>? getStreams = null)
    {
        return MapEpisodes(episodes, showData, AnimeListMapping.ResolveFirstSeason, getStreams);
    }

    /// <summary>
    /// Analyzes audio streams on an episode item to categorize it as Subbed, Dubbed, or Subbed/Dubbed.
    /// </summary>
    /// <param name="episode">The Jellyfin episode entity.</param>
    /// <param name="mediaStreams">Optional explicit collection of media streams from the media source manager.</param>
    /// <returns>Audio classification string or null if unresolvable.</returns>
    public static string? ClassifyAudioStreams(Episode episode, IReadOnlyList<MediaStream>? mediaStreams = null)
    {
        // Guard against null episode
        if (episode == null)
        {
            return null;
        }

        // ---------------------------------------------------------------------
        // Media Stream Candidate Selection
        // ---------------------------------------------------------------------
        // First check explicit streams passed from IMediaSourceManager;
        // fall back to episode entity property if streams were already populated.
        // ---------------------------------------------------------------------
        var streams = mediaStreams ?? episode.GetMediaStreams();
        if (streams == null || streams.Count == 0)
        {
            return null;
        }

        var hasJapaneseAudio = false;
        var hasDubbedAudio = false;

        // Iterate through all media streams inspecting audio tracks
        foreach (var stream in streams)
        {
            if (stream.Type != MediaStreamType.Audio)
            {
                continue;
            }

            var lang = (stream.Language ?? string.Empty).Trim().ToLowerInvariant();
            var title = (stream.Title ?? string.Empty).Trim().ToLowerInvariant();

            // Detect Japanese language tracks
            if (lang == "ja" || lang == "jpn" || lang == "japanese" || title.Contains("japanese", StringComparison.Ordinal))
            {
                hasJapaneseAudio = true;
            }
            else if (lang == "en" || lang == "eng" || lang == "english" || title.Contains("english", StringComparison.Ordinal) || title.Contains("dub", StringComparison.Ordinal))
            {
                // Detect English or designated dub audio tracks
                hasDubbedAudio = true;
            }
            else if (!string.IsNullOrEmpty(lang) && lang != "und")
            {
                // Any other explicit non-Japanese language track indicates a dubbed release
                hasDubbedAudio = true;
            }
        }

        // Formulate final audio verdict
        if (hasJapaneseAudio && hasDubbedAudio)
        {
            return "Subbed/Dubbed";
        }

        if (hasJapaneseAudio)
        {
            return "Subbed";
        }

        if (hasDubbedAudio)
        {
            return "Dubbed";
        }

        return null;
    }

    /// <summary>
    /// Maps episode markers and audio verdicts using the numbering rule for the series.
    /// </summary>
    /// <param name="episodes">Episodes available in the library.</param>
    /// <param name="showData">The reference markers, if available.</param>
    /// <param name="resolveEpisodeNumber">The resolver for the reference episode number.</param>
    /// <param name="getStreams">Optional provider for media streams.</param>
    /// <returns>Episode and season verdicts.</returns>
    internal static (Dictionary<string, EpisodeVerdict> Episodes, Dictionary<string, SeasonVerdict> Seasons) MapEpisodes(
        IReadOnlyList<Episode> episodes,
        CachedShowData? showData,
        Func<Episode, int?> resolveEpisodeNumber,
        Func<Episode, IReadOnlyList<MediaStream>?>? getStreams)
    {
        var episodeResults = new Dictionary<string, EpisodeVerdict>(StringComparer.OrdinalIgnoreCase);
        var seasonResults = new Dictionary<string, SeasonVerdict>(StringComparer.OrdinalIgnoreCase);

        // Guard against empty episode lists
        if (episodes == null || episodes.Count == 0)
        {
            return (episodeResults, seasonResults);
        }

        // Track audio verdicts per season to compute aggregated season classifications
        var seasonAudioTracking = new Dictionary<Guid, List<string>>();

        // Process each episode sequentially
        foreach (var episode in episodes)
        {
            var epKey = episode.Id.ToString("N", CultureInfo.InvariantCulture);

            // -----------------------------------------------------------------
            // Resolve Media Streams for Audio Classification
            // -----------------------------------------------------------------
            // Prefer streams supplied via the media source manager delegate to guarantee
            // relational database rows are queried even when GetItemList bypassed them.
            // -----------------------------------------------------------------
            var streams = getStreams != null ? getStreams(episode) : null;
            var audioVerdict = ClassifyAudioStreams(episode, streams);

            // Record audio in season tracking map
            if (episode.SeasonId != Guid.Empty && !string.IsNullOrEmpty(audioVerdict))
            {
                if (!seasonAudioTracking.TryGetValue(episode.SeasonId, out var audioList))
                {
                    audioList = new List<string>();
                    seasonAudioTracking[episode.SeasonId] = audioList;
                }

                audioList.Add(audioVerdict);
            }

            // -----------------------------------------------------------------
            // Resolve Canonical Episode Classification (Kind & Recap)
            // -----------------------------------------------------------------
            // When showData is populated, the series was successfully matched
            // to a recognized anime entry in the AnimeFillerList directory.
            // -----------------------------------------------------------------
            string? kind = null;
            var isRecap = false;

            if (showData != null)
            {
                // Compute the absolute episode sequence number candidate
                var candidateNumber = resolveEpisodeNumber(episode);

                // Check if candidate number exists in the parsed marker dictionary
                if (candidateNumber.HasValue && showData.Episodes.TryGetValue(candidateNumber.Value, out var marker))
                {
                    // Map provider enum to standardized client contract strings
                    kind = marker.Kind switch
                    {
                        AnimeEpisodeKind.Filler => "Filler",
                        AnimeEpisodeKind.Mixed => "Mixed",
                        AnimeEpisodeKind.AnimeCanon => "AnimeCanon",
                        AnimeEpisodeKind.MangaCanon => "MangaCanon",
                        _ => null,
                    };

                    isRecap = marker.Recap;
                }
            }

            // Store episode verdict
            episodeResults[epKey] = new EpisodeVerdict
            {
                Kind = kind,
                Recap = isRecap,
                Audio = audioVerdict,
            };
        }

        // Aggregate season audio classifications
        foreach (var (seasonId, audioList) in seasonAudioTracking)
        {
            var seasonKey = seasonId.ToString("N", CultureInfo.InvariantCulture);
            var aggregated = AggregateSeasonAudio(audioList);

            if (!string.IsNullOrEmpty(aggregated))
            {
                seasonResults[seasonKey] = new SeasonVerdict
                {
                    Audio = aggregated,
                };
            }
        }

        return (episodeResults, seasonResults);
    }

    /// <summary>
    /// Aggregates multiple episode audio verdicts into a coherent season-level verdict.
    /// </summary>
    /// <param name="audioVerdicts">List of episode audio classifications.</param>
    /// <returns>Aggregated classification string.</returns>
    private static string? AggregateSeasonAudio(List<string> audioVerdicts)
    {
        if (audioVerdicts.Count == 0)
        {
            return null;
        }

        // If any episode offers both sub and dub, or if both exist in the season, return Subbed/Dubbed
        var hasSub = audioVerdicts.Any(v => v.Contains("Subbed", StringComparison.Ordinal));
        var hasDub = audioVerdicts.Any(v => v.Contains("Dubbed", StringComparison.Ordinal));

        if (hasSub && hasDub)
        {
            return "Subbed/Dubbed";
        }

        if (hasSub)
        {
            return "Subbed";
        }

        if (hasDub)
        {
            return "Dubbed";
        }

        return null;
    }
}
