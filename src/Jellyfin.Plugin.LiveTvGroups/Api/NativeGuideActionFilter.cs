using System;
using System.Collections;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.LiveTv;
using Jellyfin.Plugin.LiveTvGroups.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveTvGroups.Api;

/// <summary>Activates authenticated group or native guide-folder visits on the original TV client, including cached provider results.</summary>
public sealed class NativeGuideActionFilter(NativeGuideActionService actions, ILogger<NativeGuideActionFilter> logger)
    : IAsyncActionFilter, IOrderedFilter
{
    internal static readonly object ActionResultKey = new();

    public int Order => -800;
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        var type = descriptor?.ControllerTypeInfo.FullName;
        var isItems = type == "Jellyfin.Api.Controllers.ItemsController" && descriptor?.ActionName is "GetItems" or "GetItemsByUserIdLegacy";
        var isChannels = type == "Jellyfin.Api.Controllers.ChannelsController" && descriptor?.ActionName == "GetChannelItems";
        var user = context.HttpContext.User;
        if ((!isItems && !isChannels) || user.Identity?.IsAuthenticated != true
            || user.FindFirst("Jellyfin-IsApiKey")?.Value != "False"
            || !SupportsClient(user.FindFirst("Jellyfin-Client")?.Value)
            || !Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var userId)
            || (context.ActionArguments.TryGetValue("userId", out var requested) && requested is Guid id && id != userId)
            || (context.ActionArguments.TryGetValue("recursive", out var recursive) && recursive is true)
            || (context.ActionArguments.TryGetValue("searchTerm", out var search) && search is string term && !string.IsNullOrWhiteSpace(term))
            || (context.ActionArguments.TryGetValue("filters", out var filters) && filters is ICollection { Count: > 0 })
            || !context.ActionArguments.TryGetValue(isItems ? "parentId" : "folderId", out var folder) || folder is not Guid parentId)
        { await next().ConfigureAwait(false); return; }
        var executed = await next().ConfigureAwait(false);
        if (executed.Exception is not null || executed.Canceled || executed.Result is not ObjectResult result
            || (result.StatusCode is int status && status != 200) || result.Value is not QueryResult<BaseItemDto> items) return;
        try
        {
            Guid? channel = isChannels && context.ActionArguments.TryGetValue("channelId", out var requestedChannel)
                && requestedChannel is Guid channelId ? channelId : null;
            var applied = await actions.OpenAsync(context.HttpContext, parentId, channel).ConfigureAwait(false);
            if (applied is null) return;
            context.HttpContext.Items[ActionResultKey] = applied;
            if (applied.DirectGroupEntry)
            {
                // The provider keeps media children for playlist synchronization. The authenticated
                // TV response shows only the guide choices if navigation was not rendered.
                result.Value = new QueryResult<BaseItemDto>(items.Items.Where(item => item.IsFolder == true).ToArray())
                {
                    TotalRecordCount = Math.Min(items.TotalRecordCount, 2),
                    StartIndex = items.StartIndex
                };
            }
            var tvTile = PlayerService.IsAndroidTvClient(context.HttpContext.User.FindFirst("Jellyfin-Client")?.Value)
                ? LiveTvTile(context, result.Value as QueryResult<BaseItemDto>) : null;
            if (applied.DirectGroupEntry || items.Items.Count != 1)
            {
                // A working button next to the guide choices: the app opens Live TV by itself (TV Guide is its first entry).
                // Only on the group's first page, so paging never repeats the button.
                if (tvTile is not null && applied.DirectGroupEntry && items.StartIndex == 0
                    && result.Value is QueryResult<BaseItemDto> shown)
                    result.Value = new QueryResult<BaseItemDto>([tvTile, .. shown.Items])
                    { TotalRecordCount = shown.TotalRecordCount + 1, StartIndex = shown.StartIndex };
                return;
            }
            var language = context.HttpContext.Request.Headers.AcceptLanguage.ToString();
            var hint = items.Items[0];
            hint.Name = applied.GroupId is null ? PluginLocalization.Text("All channels selected for this TV", language)
                : PluginLocalization.Text("Group selected for this TV: ", language) + applied.GroupName;
            hint.Overview = PluginLocalization.Text("Open Live TV → TV Guide", language) + ". "
                + PluginLocalization.Text("The native TV guide opens in ordinary Live TV. Select TV Guide there. Reopen the app if its old channel list remains cached.", language);
            if (tvTile is not null)
                result.Value = new QueryResult<BaseItemDto>([tvTile, hint]) { TotalRecordCount = 2, StartIndex = items.StartIndex };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { logger.LogWarning(error, "Native guide TV action could not be completed. Existing guide and folder fallback retained."); }
    }

    /// <summary>Jellyfin's own Live TV view as a tile. The Android TV app opens it locally, without remote commands.</summary>
    private BaseItemDto? LiveTvTile(ActionExecutingContext context, QueryResult<BaseItemDto>? shown)
    {
        try
        {
            var liveTv = context.HttpContext.RequestServices.GetService(typeof(ILiveTvManager)) as ILiveTvManager;
            if (liveTv?.GetInternalLiveTvFolder(CancellationToken.None) is not UserView { CollectionType: CollectionType.livetv } view
                || view.Id == Guid.Empty) return null;
            var language = context.HttpContext.Request.Headers.AcceptLanguage.ToString();
            return new BaseItemDto
            {
                Id = view.Id,
                ServerId = shown?.Items.FirstOrDefault()?.ServerId,
                Name = PluginLocalization.Text("Open Live TV → TV Guide", language),
                Overview = PluginLocalization.Text("Opens Live TV with the TV Guide. It shows only the selected group's channels on this TV.", language),
                Type = BaseItemKind.UserView,
                CollectionType = CollectionType.livetv,
                IsFolder = true,
                DisplayPreferencesId = view.DisplayPreferencesId.ToString("N", System.Globalization.CultureInfo.InvariantCulture)
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogDebug(error, "Live TV view unavailable for the Open Live TV tile.");
            return null;
        }
    }

    internal static bool SupportsClient(string? client)
        => SupportsClient(client, WholphinCompatibilityFilter.WholphinTargetsEnabled());

    internal static bool SupportsClient(string? client, bool wholphinTargetsEnabled)
        => PlayerService.IsAndroidTvClient(client)
            || (PlayerService.IsWholphinClient(client) && wholphinTargetsEnabled);
}
