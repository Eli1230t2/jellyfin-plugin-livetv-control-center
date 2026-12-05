using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveTvGroups.Channel;
using Jellyfin.Plugin.LiveTvGroups.Configuration;
using Jellyfin.Plugin.LiveTvGroups.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveTvGroups.Api;

/// <summary>
/// Returns a TV's guide to all channels when the TV app leaves the guide: it loads its home screen
/// (app start or return), opens the Control Center main screen, or goes back to a Control Center folder.
/// </summary>
public sealed class NativeGuideResetFilter(NativeGuideService scopes, ILibraryManager library,
    ILogger<NativeGuideResetFilter> logger) : IAsyncActionFilter, IOrderedFilter
{
    // Runs before the folder action (-800) so that entering a group still selects it afterwards.
    public int Order => -950;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        try { Reset(context); }
        catch (Exception error) when (error is not OperationCanceledException)
        { logger.LogWarning(error, "Automatic TV guide reset failed; the current guide selection is kept."); }
        await next().ConfigureAwait(false);
    }

    private void Reset(ActionExecutingContext context)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var principal = context.HttpContext.User;
        var device = principal.FindFirst("Jellyfin-DeviceId")?.Value;
        if (principal.Identity?.IsAuthenticated != true
            || !string.Equals(principal.FindFirst("Jellyfin-IsApiKey")?.Value, "False", StringComparison.OrdinalIgnoreCase)
            || !PlayerService.IsNativeGuideClient(principal.FindFirst("Jellyfin-Client")?.Value)
            || string.IsNullOrWhiteSpace(device)
            || !Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty) return;

        var reason = Classify(context, configuration, out var always);
        if (reason is null) return;
        var selection = scopes.GetSelection(userId, device);
        if (selection is null) return;
        if (!always && scopes.Activity?.MayResetOnNavigation(userId, device) == false) return;
        scopes.ClearSelection(userId, device, selection);
        logger.LogInformation("TV guide for user {UserId}, device {DeviceId} returned to all channels ({Reason}).", userId, device, reason);
    }

    /// <summary>Names the navigation signal of this request, or null when it is not one.</summary>
    internal string? Classify(ActionExecutingContext context, PluginConfiguration configuration, out bool always)
    {
        always = false;
        var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        var type = descriptor?.ControllerTypeInfo.FullName;
        var action = descriptor?.ActionName;
        var arguments = context.ActionArguments;

        // The TV app's home screen loads the library list. Its background launcher-row job asks with an
        // explicit includeHidden value and is ignored, so it can never reset a guide that is in use.
        if (type == "Jellyfin.Api.Controllers.UserViewsController" && action is "GetUserViews" or "GetUserViewsLegacy")
            return configuration.ResetGuideOnHome && !context.HttpContext.Request.Query.ContainsKey("includeHidden") ? "home screen" : null;

        var pluginId = GroupsChannel.GetInternalId(library);
        // Opening the Control Center main screen from the library list.
        if (configuration.ResetGuideOnControlCenter && IsUnfilteredBrowse(arguments))
        {
            if (type == "Jellyfin.Api.Controllers.ItemsController" && action is "GetItems" or "GetItemsByUserIdLegacy"
                && arguments.TryGetValue("parentId", out var parent) && parent is Guid parentId && parentId == pluginId)
            { always = true; return "Control Center main screen"; }
            if (type == "Jellyfin.Api.Controllers.ChannelsController" && action == "GetChannelItems"
                && arguments.TryGetValue("channelId", out var channel) && channel is Guid channelId && channelId == pluginId
                && (!arguments.TryGetValue("folderId", out var folder) || folder is null))
            { always = true; return "Control Center main screen"; }
        }

        // Going back to a screen makes the TV app reload the item that had focus there.
        if (type == "Jellyfin.Api.Controllers.UserLibraryController" && action is "GetItem" or "GetItemLegacy"
            && arguments.TryGetValue("itemId", out var requested) && requested is Guid itemId)
        {
            if (itemId == pluginId) return configuration.ResetGuideOnHome || configuration.ResetGuideOnControlCenter ? "back to the Control Center entry" : null;
            var item = library.GetItemById(itemId);
            if (item is Folder && item.ChannelId == pluginId)
                return configuration.ResetGuideOnControlCenter ? "back in Control Center" : null;
            if (item is UserView or CollectionFolder)
                return configuration.ResetGuideOnHome ? "back to a library" : null;
        }
        return null;
    }

    private static bool IsUnfilteredBrowse(IDictionary<string, object?> arguments)
        => !(arguments.TryGetValue("searchTerm", out var search) && search is string term && !string.IsNullOrWhiteSpace(term))
            && !(arguments.TryGetValue("recursive", out var recursive) && recursive is true);
}
