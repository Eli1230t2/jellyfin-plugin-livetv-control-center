using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.LiveTvGroups.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveTvGroups.Api;

/// <summary>
/// Limits the TV app's "On Now" and "Coming Up" rows to the channels of the group picked for that TV.
/// Core has no channel argument on this action, so the filtered program query is run here instead.
/// </summary>
public sealed class NativeGuideProgramFilter(NativeGuideService scopes, IUserManager users, ILiveTvManager liveTv,
    ILogger<NativeGuideProgramFilter> logger) : IAsyncActionFilter, IOrderedFilter
{
    public int Order => -900;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        var principal = context.HttpContext.User;
        var device = principal.FindFirst("Jellyfin-DeviceId")?.Value;
        if (Plugin.Instance?.Configuration.FilterTvProgramRows == false
            || descriptor?.ControllerTypeInfo.FullName != "Jellyfin.Api.Controllers.LiveTvController"
            || descriptor.ActionName != "GetRecommendedPrograms"
            || principal.Identity?.IsAuthenticated != true
            || !PlayerService.IsNativeGuideClient(principal.FindFirst("Jellyfin-Client")?.Value)
            || !string.Equals(principal.FindFirst("Jellyfin-IsApiKey")?.Value, "False", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(device)
            || !Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty
            || (context.ActionArguments.TryGetValue("userId", out var requested) && requested is Guid requestedId && requestedId != userId))
        { await next().ConfigureAwait(false); return; }

        QueryResult<MediaBrowser.Model.Dto.BaseItemDto>? filtered = null;
        try
        {
            NativeGuideChannelFilter.ResetIfIdle(scopes, userId, device, logger);
            var user = users.GetUserById(userId);
            var selection = scopes.GetSelection(userId, device);
            var allowed = user is null || selection is null ? null : scopes.Resolve(user, selection);
            if (user is not null && allowed is { Count: > 0 })
            {
                var arguments = context.ActionArguments;
                T? Arg<T>(string name) where T : struct => arguments.TryGetValue(name, out var value) && value is T typed ? typed : null;
                IReadOnlyList<T> List<T>(string name) => arguments.TryGetValue(name, out var value) && value is T[] array ? array : [];

                var query = new InternalItemsQuery(user)
                {
                    ChannelIds = allowed.ToArray(),
                    IsAiring = Arg<bool>("isAiring"),
                    HasAired = Arg<bool>("hasAired"),
                    IsSeries = Arg<bool>("isSeries"),
                    IsMovie = Arg<bool>("isMovie"),
                    IsNews = Arg<bool>("isNews"),
                    IsKids = Arg<bool>("isKids"),
                    IsSports = Arg<bool>("isSports"),
                    StartIndex = Arg<int>("startIndex"),
                    Limit = Arg<int>("limit"),
                    EnableTotalRecordCount = Arg<bool>("enableTotalRecordCount") ?? true,
                    GenreIds = List<Guid>("genreIds").ToArray(),
                    OrderBy = [(ItemSortBy.StartDate, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending)]
                };
                var options = new DtoOptions { Fields = List<ItemFields>("fields") };
                options.EnableImages = Arg<bool>("enableImages") ?? true;
                if (Arg<int>("imageTypeLimit") is int limit) options.ImageTypeLimit = limit;
                if (Arg<bool>("enableUserData") is bool userData) options.EnableUserData = userData;
                if (List<ImageType>("enableImageTypes") is { Count: > 0 } types) options.ImageTypes = types;

                filtered = await liveTv.GetPrograms(query, options, context.HttpContext.RequestAborted).ConfigureAwait(false);
                logger.LogDebug("TV program row for user {UserId}, device {DeviceId} limited to {Count} channels.", userId, device, allowed.Count);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Could not limit the TV program row for user {UserId}, device {DeviceId}; showing all channels.", userId, device);
            filtered = null;
        }

        if (filtered is null) { await next().ConfigureAwait(false); return; }
        context.Result = new ObjectResult(filtered) { StatusCode = 200, DeclaredType = typeof(QueryResult<MediaBrowser.Model.Dto.BaseItemDto>) };
    }
}
