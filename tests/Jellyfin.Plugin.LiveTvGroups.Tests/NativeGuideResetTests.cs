using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Plugin.LiveTvGroups.Api;
using Jellyfin.Plugin.LiveTvGroups.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.LiveTvGroups.Tests;

public class NativeGuideResetTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Guid Group(AccessFixture f)
    {
        var group = Guid.NewGuid();
        f.Store.Update(f.Alice.Id, d => { d.Groups.Add(new() { Id = group, Name = "News", Channels = [GroupService.ToRef(f.News)] }); return true; });
        return group;
    }

    private static DefaultHttpContext Http(AccessFixture f, string client = "Jellyfin for Android TV", string? query = null)
    {
        var http = f.Http(f.Alice);
        http.User = new(new ClaimsIdentity([new("Jellyfin-UserId", f.Alice.Id.ToString()),
            new("Jellyfin-DeviceId", "tv"), new("Jellyfin-Client", client), new("Jellyfin-IsApiKey", "False")], "test"));
        if (query is not null) http.Request.QueryString = new QueryString(query);
        return http;
    }

    private static async Task Send(AccessFixture f, NativeGuideService service, Type controller, string actionName,
        Dictionary<string, object?> args, DefaultHttpContext? http = null, Guid? pluginId = null)
    {
        var id = pluginId ?? Guid.NewGuid();
        var library = InterfaceStub.Create<ILibraryManager>((m, a) => m.Name switch
        {
            "GetNewItemId" => id,
            "GetItemById" => null,
            _ => throw new NotSupportedException(m.Name)
        });
        var action = new ActionContext(http ?? Http(f), new RouteData(), new ControllerActionDescriptor
        { ControllerTypeInfo = controller.GetTypeInfo(), ActionName = actionName }, new ModelStateDictionary());
        var context = new ActionExecutingContext(action, [], args, new object());
        var filter = new NativeGuideResetFilter(service, library, NullLogger<NativeGuideResetFilter>.Instance);
        await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, [], new object())));
    }

    private static Task Home(AccessFixture f, NativeGuideService service, string? query = null)
        => Send(f, service, typeof(Jellyfin.Api.Controllers.UserViewsController), "GetUserViews",
            new() { ["userId"] = null }, Http(f, query: query));

    [Fact]
    public async Task HomeScreenResetsOnlyAfterTheGuideWasUsedOrTheGraceEnded()
    {
        using var f = new AccessFixture();
        var clock = new Clock();
        var activity = new NativeGuideActivity(clock);
        var service = new NativeGuideService(f.Store, f.Groups, activity);
        var group = Group(f);

        service.Set(f.Alice, "tv", group);
        await Home(f, service);
        Assert.Equal(group, service.Get(f.Alice.Id, "tv")); // pick → go to Live TV via Home keeps the group

        activity.GuideUsed(f.Alice.Id, "tv");
        await Home(f, service, "?includeHidden=false"); // background launcher-row job
        Assert.Equal(group, service.Get(f.Alice.Id, "tv"));
        await Home(f, service);
        Assert.Null(service.Get(f.Alice.Id, "tv"));

        service.Set(f.Alice, "tv", group);
        clock.Now += NativeGuideActivity.SelectionGrace + TimeSpan.FromSeconds(1);
        await Home(f, service);
        Assert.Null(service.Get(f.Alice.Id, "tv"));
    }

    [Fact]
    public async Task ControlCenterMainScreenAlwaysResetsAndOtherClientsAreIgnored()
    {
        using var f = new AccessFixture();
        var service = new NativeGuideService(f.Store, f.Groups, new NativeGuideActivity(new Clock()));
        var group = Group(f);
        var plugin = Guid.NewGuid();

        service.Set(f.Alice, "tv", group);
        await Send(f, service, typeof(Jellyfin.Api.Controllers.ItemsController), "GetItems",
            new() { ["parentId"] = plugin }, Http(f, client: "Jellyfin Web"), plugin);
        Assert.Equal(group, service.Get(f.Alice.Id, "tv"));

        await Send(f, service, typeof(Jellyfin.Api.Controllers.ItemsController), "GetItems",
            new() { ["parentId"] = Guid.NewGuid() }, pluginId: plugin);
        Assert.Equal(group, service.Get(f.Alice.Id, "tv"));

        await Send(f, service, typeof(Jellyfin.Api.Controllers.ItemsController), "GetItems",
            new() { ["parentId"] = plugin }, pluginId: plugin);
        Assert.Null(service.Get(f.Alice.Id, "tv"));
    }

    [Fact]
    public void IdleTimeCountsFromTheLastGuideUse()
    {
        var clock = new Clock();
        var activity = new NativeGuideActivity(clock);
        var user = Guid.NewGuid();
        Assert.False(activity.IsIdle(user, "tv", TimeSpan.FromMinutes(30)));
        activity.Selected(user, "tv");
        clock.Now += TimeSpan.FromMinutes(20);
        activity.GuideUsed(user, "tv");
        clock.Now += TimeSpan.FromMinutes(20);
        Assert.False(activity.IsIdle(user, "tv", TimeSpan.FromMinutes(30)));
        clock.Now += TimeSpan.FromMinutes(11);
        Assert.True(activity.IsIdle(user, "tv", TimeSpan.FromMinutes(30)));
        Assert.False(activity.IsIdle(user, "tv", TimeSpan.Zero));
    }
}
