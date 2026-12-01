// <copyright file="MergedRowsController.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

#pragma warning disable CA1848 // Use LoggerMessage delegates for performance

namespace Litefin.Plugin.Controllers;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

/// <summary>
/// REST API controller that exposes endpoints to retrieve merged Continue Watching and Next Up items.
/// </summary>
[ApiController]
[Authorize]
[Route("Litefin/[controller]")]
[Produces(MediaTypeNames.Application.Json)]
public class MergedRowsController : ControllerBase
{
    // Define the core managers used for querying series information and items database
    private readonly IUserManager userManager;
    private readonly ILibraryManager libraryManager;
    private readonly ITVSeriesManager tvSeriesManager;
    private readonly IDtoService dtoService;
    private readonly IUserDataManager userDataManager;
    private readonly IServerConfigurationManager? serverConfigurationManager;
    private readonly ILogger<MergedRowsController> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MergedRowsController"/> class.
    /// </summary>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="tvSeriesManager">Instance of the <see cref="ITVSeriesManager"/> interface.</param>
    /// <param name="dtoService">Instance of the <see cref="IDtoService"/> interface.</param>
    /// <param name="userDataManager">Instance of the <see cref="IUserDataManager"/> interface.</param>
    /// <param name="loggerFactory">Instance of the <see cref="ILoggerFactory"/> interface.</param>
    /// <param name="serverConfigurationManager">Optional instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    public MergedRowsController(
        IUserManager userManager,
        ILibraryManager libraryManager,
        ITVSeriesManager tvSeriesManager,
        IDtoService dtoService,
        IUserDataManager userDataManager,
        ILoggerFactory loggerFactory,
        IServerConfigurationManager? serverConfigurationManager = null)
    {
        // Bind the injected service interfaces to local fields
        this.userManager = userManager;
        this.libraryManager = libraryManager;
        this.tvSeriesManager = tvSeriesManager;
        this.dtoService = dtoService;
        this.userDataManager = userDataManager;
        this.logger = loggerFactory.CreateLogger<MergedRowsController>();
        this.serverConfigurationManager = serverConfigurationManager;
    }

    /// <summary>
    /// Gets a single merged and deduplicated list containing both Continue Watching and Next Up rows.
    /// </summary>
    /// <param name="userId">Optional. The user id to get the merged list for.</param>
    /// <param name="limit">Optional. The maximum number of records to return for each query.</param>
    /// <param name="fields">Optional. Specify additional fields of information to return in the output.</param>
    /// <param name="nextUpDateCutoff">Optional. Starting cutoff date of shows to show in Next Up section.</param>
    /// <param name="watchedThreshold">Optional. Mark as watched completion threshold percentage (1-100). If omitted or invalid, the server's MaxResumePct is used.</param>
    /// <param name="enableRewatching">Optional. If true, includes already-watched episodes in the Next Up query and output.</param>
    /// <response code="200">Returns the merged list of base item DTOs.</response>
    /// <response code="404">If the user is not found on the server.</response>
    /// <returns>A merged query result list of BaseItemDto.</returns>
    [HttpGet("ContinueAndNextUp")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<QueryResult<BaseItemDto>> GetContinueAndNextUp(
        [FromQuery] Guid? userId,
        [FromQuery] int? limit,
        [FromQuery] string? fields,
        [FromQuery] DateTime? nextUpDateCutoff,
        [FromQuery] int? watchedThreshold,
        [FromQuery] bool? enableRewatching)
    {
        // Log query details for debugging performance
        this.logger.LogInformation("Processing GetContinueAndNextUp API request for user: {UserId}", userId);

        // Retrieve user security claim ID from identity if the query parameter is not explicitly defined
        var targetUserId = userId;
        if (!targetUserId.HasValue)
        {
            var claimsUserId = this.User.Claims.FirstOrDefault(c => c.Type.Equals("Jellyfin-UserId", StringComparison.OrdinalIgnoreCase))?.Value;
            if (Guid.TryParse(claimsUserId, out var parsedGuid))
            {
                targetUserId = parsedGuid;
            }
        }

        // If still no user id is resolvable, throw bad request
        if (!targetUserId.HasValue)
        {
            return this.BadRequest("User ID must be provided in request or claims.");
        }

        // Fetch matching user entity using the resolved Guid
        var user = this.userManager.GetUserById(targetUserId.Value);
        if (user == null)
        {
            this.logger.LogWarning("User entity lookup failed for UserID: {UserId}", targetUserId.Value);
            return this.NotFound("User not found.");
        }

        // Set default row limit size if none is requested by the client
        var rowLimit = limit ?? 12;

        // Determine the completion threshold fraction used to decide if an item is considered finished/watched.
        // Fall back to server's configured MaxResumePct if client did not supply an explicit percentage.
        var defaultMaxResumePct = this.serverConfigurationManager?.Configuration.MaxResumePct ?? 90;
        var thresholdPercentage = (watchedThreshold.HasValue && watchedThreshold.Value is >= 1 and <= 100)
            ? watchedThreshold.Value
            : (defaultMaxResumePct > 0 && defaultMaxResumePct <= 100 ? defaultMaxResumePct : 90);
        var thresholdFraction = thresholdPercentage / 100.0;

        ItemFields[]? parsedFields = null;
        if (!string.IsNullOrWhiteSpace(fields))
        {
            parsedFields = fields
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => Enum.TryParse<ItemFields>(s, true, out var f) ? (ItemFields?)f : null)
                .Where(f => f.HasValue)
                .Select(f => f!.Value)
                .ToArray();
        }

        // Configure DTO serialization options. If fields are provided, use them;
        // otherwise default to minimal fields to avoid sending heavy unneeded metadata.
        var dtoOptions = new DtoOptions(allFields: false)
        {
            Fields = parsedFields is { Length: > 0 } ? parsedFields : [ItemFields.PrimaryImageAspectRatio, ItemFields.MediaSourceCount],
            EnableImages = true,
            EnableUserData = true,
            ImageTypeLimit = 1,
        };

        // Fetch resume items (Continue Watching list) sorted by play date order.
        // Explicitly restrict to playable video items (Movies, Episodes, Videos) and non-folders.
        // In Jellyfin 12+, IsResumable rollup treats Season and Series folders as resumable
        // when child episodes have progress; restricting types and flags prevents container folders from leaking.
        this.logger.LogDebug("Querying resume items from LibraryManager.");
        var resumeItemsResult = this.libraryManager.GetItemsResult(new InternalItemsQuery(user)
        {
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            IsResumable = true,
            StartIndex = 0,
            Limit = rowLimit,
            Recursive = true,
            DtoOptions = dtoOptions,
            IsVirtualItem = false,
            CollapseBoxSetItems = false,
            IsFolder = false,
            MediaTypes = [MediaType.Video],
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video],
        });

        // Query the next up series episodes (Next Up list) using series manager.
        // In Next Up, we set EnableResumable = false so episodes already in progress
        // are handled strictly by the Continue Watching query and not duplicated or shown prematurely.
        var includeRewatching = enableRewatching.GetValueOrDefault(false);
        this.logger.LogDebug("Querying NextUp items from TVSeriesManager (EnableRewatching={EnableRewatching}).", includeRewatching);
        var nextUpQuery = new NextUpQuery
        {
            User = user,
            Limit = rowLimit,
            EnableResumable = false,
            EnableRewatching = includeRewatching,
            NextUpDateCutoff = nextUpDateCutoff ?? DateTime.MinValue,
        };

        var nextUpResult = this.tvSeriesManager.GetNextUp(nextUpQuery, dtoOptions);

        // Combine both lists, deduplicating elements by their unique base item ID and sorting chronologically
        var itemsWithActivity = new List<(BaseItem Item, DateTime ActivityDate)>();

        // Process Resume Items (Continue Watching)
        if (resumeItemsResult.Items != null)
        {
            foreach (var item in resumeItemsResult.Items)
            {
                // Defensive guard: Discard null entries, folder containers, or unexpected Season/Series objects
                if (item == null || item.IsFolder || item is MediaBrowser.Controller.Entities.TV.Season || item is MediaBrowser.Controller.Entities.TV.Series)
                {
                    continue;
                }

                // Query the user playback state associated with this item
                var userData = this.userDataManager.GetUserData(user, item);
                if (userData == null)
                {
                    continue;
                }

                // Exclude items that are already marked as played/watched
                if (userData.Played)
                {
                    continue;
                }

                // Exclude items where recorded playback position is zero or unstarted
                var positionTicks = userData.PlaybackPositionTicks;
                if (positionTicks <= 0)
                {
                    continue;
                }

                // Exclude items that have reached or passed the mark as watched threshold
                var runtimeTicks = item.RunTimeTicks ?? 0;
                if (runtimeTicks > 0)
                {
                    var progressFraction = (double)positionTicks / runtimeTicks;
                    if (progressFraction >= thresholdFraction)
                    {
                        continue;
                    }
                }

                var activityDate = userData.LastPlayedDate ?? item.DateCreated;
                itemsWithActivity.Add((item, activityDate));
            }
        }

        // Process Next Up Items and interweave them based on parent series activity
        if (nextUpResult.Items != null)
        {
            foreach (var item in nextUpResult.Items)
            {
                // Defensive guard: Ensure item is a valid playable leaf entity
                if (item == null || item.IsFolder || item is MediaBrowser.Controller.Entities.TV.Season || item is MediaBrowser.Controller.Entities.TV.Series)
                {
                    continue;
                }

                // Avoid duplicate items if they are already present
                if (itemsWithActivity.Any(x => x.Item.Id == item.Id))
                {
                    continue;
                }

                // Query user playback metadata for this next up episode
                var userData = this.userDataManager.GetUserData(user, item);

                // Exclude next-up items that are already marked played unless rewatching is enabled
                if (!includeRewatching && userData?.Played == true)
                {
                    continue;
                }

                // Exclude next-up items that have resume progress or exceed watched threshold
                var nextUpPositionTicks = userData?.PlaybackPositionTicks ?? 0;
                var nextUpRuntimeTicks = item.RunTimeTicks ?? 0;
                if (nextUpPositionTicks > 0)
                {
                    if (nextUpRuntimeTicks > 0)
                    {
                        var progressFraction = (double)nextUpPositionTicks / nextUpRuntimeTicks;
                        if (progressFraction >= thresholdFraction)
                        {
                            continue;
                        }
                    }

                    // Any item with playback progress belongs in Continue Watching, not Next Up
                    continue;
                }

                DateTime? activityDate = null;

                // For next-up episodes, rank the series the way Jellyfin's own Next Up does:
                // by when the furthest-watched (highest season/episode) episode was played.
                // Rewatching or marking an earlier episode therefore does not move the series up.
                if (item is MediaBrowser.Controller.Entities.TV.Episode episode && episode.SeriesId != Guid.Empty)
                {
                    var lastWatchedEpisodes = this.libraryManager.GetItemList(new InternalItemsQuery(user)
                    {
                        AncestorIds = [episode.SeriesId],
                        IncludeItemTypes = [BaseItemKind.Episode],
                        IsPlayed = true,
                        IsVirtualItem = false,
                        OrderBy = [(ItemSortBy.ParentIndexNumber, SortOrder.Descending), (ItemSortBy.IndexNumber, SortOrder.Descending)],
                        Limit = 1,
                        Recursive = true,
                    });

                    // Specials (season 0) sort last, so a special here means no regular episode was played
                    if (lastWatchedEpisodes.Count > 0 && lastWatchedEpisodes[0].ParentIndexNumber != 0)
                    {
                        var epUserData = this.userDataManager.GetUserData(user, lastWatchedEpisodes[0]);
                        activityDate = epUserData?.LastPlayedDate;
                    }
                }

                // Fallback to the episode's own last played date or creation date
                if (!activityDate.HasValue)
                {
                    activityDate = userData?.LastPlayedDate ?? item.DateCreated;
                }

                // Discard next-up items whose series activity is older than the configured cutoff limit
                if (nextUpDateCutoff.HasValue && activityDate.HasValue && activityDate.Value < nextUpDateCutoff.Value)
                {
                    continue;
                }

                itemsWithActivity.Add((item, activityDate.Value));
            }
        }

        // Sort descending by activity date so the most recently active item appears first (Plex-style)
        // We constrain the results to the exact rowLimit requested by the client
        var finalSlice = itemsWithActivity
            .OrderByDescending(x => x.ActivityDate)
            .Select(x => x.Item)
            .Take(rowLimit)
            .ToList();

        // Convert raw server entities into presentation DTO format
        var dtos = this.dtoService.GetBaseItemDtos(finalSlice, dtoOptions, user);

        // Map DTOs back to the exact OrderByDescending activity date sequence of finalSlice
        var dtoMap = dtos.ToDictionary(x => x.Id);
        var orderedDtos = finalSlice
            .Select(x => dtoMap.TryGetValue(x.Id, out var dto) ? dto : null)
            .Where(x => x != null)
            .Select(x => x!)
            .ToList();

        // Package the results in a query wrapper response
        return this.Ok(new QueryResult<BaseItemDto>(
            0,
            orderedDtos.Count,
            orderedDtos));
    }
}
