// <copyright file="AnimeEpisodeMapperTests.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin.Tests;

using System;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Litefin.Plugin.Models;
using Litefin.Plugin.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Xunit;

public class AnimeEpisodeMapperTests
{
    // Naruto entry from https://github.com/Anime-Lists/anime-lists/blob/master/anime-list.xml.
    private static readonly AnimeListMapping Mapping = new(XDocument.Parse("""
        <anime-list>
          <anime anidbid="239" tvdbid="78857" defaulttvdbseason="a" tmdbtv="46260" tmdbseason="a">
            <name>Naruto</name>
            <mapping-list>
              <mapping anidbseason="1" tvdbseason="1" start="1" end="35"/>
              <mapping anidbseason="1" tvdbseason="2" start="36" end="83" offset="-35"/>
              <mapping anidbseason="1" tvdbseason="3" start="84" end="131" offset="-83"/>
              <mapping anidbseason="1" tvdbseason="4" start="132" end="179" offset="-131"/>
              <mapping anidbseason="1" tvdbseason="5" start="180" end="220" offset="-179"/>
            </mapping-list>
          </anime>
          <anime anidbid="1456" tvdbid="78857" defaulttvdbseason="0"/>
        </anime-list>
        """));

    [Theory]
    [InlineData(3, 26, 109, "MangaCanon", "")]
    [InlineData(4, 12, 143, "Filler", "")]
    [InlineData(3, 26, 109, "MangaCanon", "official")]
    [InlineData(4, 12, 143, "Filler", "aired")]
    public void MapsNarutoWithOnlySeasonsThreeThroughFive(int season, int number, int absolute, string expected, string order)
    {
        var series = CreateNaruto();
        series.DisplayOrder = order;
        var episodes = new[] { (Season: 3, Count: 48), (Season: 4, Count: 48), (Season: 5, Count: 41) }
            .SelectMany(group => Enumerable.Range(1, group.Count).Select(index => CreateEpisode(group.Season, index)))
            .ToArray();
        var target = Array.Find(episodes, episode => episode.ParentIndexNumber == season && episode.IndexNumber == number)!;
        var resolver = AnimeListMapping.ForSeries(series, Mapping);
        var markers = CreateMarkers();

        Assert.Equal(absolute, resolver(target));
        var (verdicts, _) = AnimeEpisodeMapper.MapEpisodes(episodes, markers, resolver, _ => []);
        Assert.Equal(expected, verdicts[EpisodeKey(target)].Kind);

        var gappyLibrary = episodes.Where(episode => episode.ParentIndexNumber != 3 || episode.IndexNumber != 48).ToArray();
        var (gappyVerdicts, _) = AnimeEpisodeMapper.MapEpisodes(gappyLibrary, markers, resolver, _ => []);
        Assert.Equal(expected, gappyVerdicts[EpisodeKey(target)].Kind);
    }

    [Fact]
    public void UsesIndexForExplicitAbsoluteOrder()
    {
        var series = CreateNaruto();
        series.DisplayOrder = "absolute";
        var episode = CreateEpisode(3, 60);

        var (verdicts, _) = AnimeEpisodeMapper.MapEpisodes(
            [episode], CreateMarkers(), AnimeListMapping.ForSeries(series, Mapping), _ => []);

        Assert.Equal("Mixed", verdicts[EpisodeKey(episode)].Kind);
    }

    [Theory]
    [InlineData(3, 26, false)]
    [InlineData(1, 26, false)]
    [InlineData(3, 1, true)]
    [InlineData(3, 60, true)]
    [InlineData(0, 26, true)]
    public void KeepsAudioWhenContentIsUnknown(int season, int number, bool hasMapping)
    {
        var episode = CreateEpisode(season, number);
        var resolver = AnimeListMapping.ForSeries(CreateNaruto(), hasMapping ? Mapping : null);
        var (verdicts, _) = AnimeEpisodeMapper.MapEpisodes(
            [episode],
            CreateMarkers(),
            resolver,
            _ => [new MediaStream { Type = MediaStreamType.Audio, Language = "jpn" }]);

        var verdict = verdicts[EpisodeKey(episode)];
        Assert.Null(verdict.Kind);
        Assert.Equal("Subbed", verdict.Audio);
    }

    [Fact]
    public void DoesNotApplyAiredMappingToDvdOrder()
    {
        var series = CreateNaruto();
        series.DisplayOrder = "dvd";
        var resolver = AnimeListMapping.ForSeries(series, Mapping);

        Assert.Null(resolver(CreateEpisode(3, 26)));
    }

    [Fact]
    public void GivesExplicitMappingsPrecedenceOverRanges()
    {
        var mapping = new AnimeListMapping(XDocument.Parse("""
            <anime-list>
              <anime tvdbid="78857" defaulttvdbseason="a">
                <mapping-list>
                  <mapping anidbseason="1" tvdbseason="3" start="84" end="131" offset="-83"/>
                  <mapping anidbseason="1" tvdbseason="3">;109-27;110-26;</mapping>
                </mapping-list>
              </anime>
            </anime-list>
            """));
        var resolver = AnimeListMapping.ForSeries(CreateNaruto(), mapping);

        Assert.Equal(110, resolver(CreateEpisode(3, 26)));
        Assert.Equal(109, resolver(CreateEpisode(3, 27)));
    }

    private static Series CreateNaruto()
    {
        var series = new Series();
        series.SetProviderId(MetadataProvider.Tvdb, "78857");
        return series;
    }

    private static Episode CreateEpisode(int season, int number)
    {
        return new Episode { Id = Guid.NewGuid(), ParentIndexNumber = season, IndexNumber = number };
    }

    private static string EpisodeKey(Episode episode)
    {
        return episode.Id.ToString("N", CultureInfo.InvariantCulture);
    }

    private static CachedShowData CreateMarkers()
    {
        return new CachedShowData
        {
            Slug = "naruto",
            Episodes =
            {
                [26] = new AnimeMarkerEpisode { Number = 26, Kind = AnimeEpisodeKind.Filler },
                [60] = new AnimeMarkerEpisode { Number = 60, Kind = AnimeEpisodeKind.Mixed },
                [109] = new AnimeMarkerEpisode { Number = 109, Kind = AnimeEpisodeKind.MangaCanon },
                [143] = new AnimeMarkerEpisode { Number = 143, Kind = AnimeEpisodeKind.Filler },
            },
        };
    }
}
