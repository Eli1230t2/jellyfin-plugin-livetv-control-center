using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.LiveTvGroups.Services;

/// <summary>Returns a TV's guide to all channels when Jellyfin ends that TV app's session (app closed or signed out).</summary>
public sealed class NativeGuideSessionReset(ISessionManager sessions, NativeGuideService scopes,
    ILogger<NativeGuideSessionReset> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.SessionEnded += OnSessionEnded;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.SessionEnded -= OnSessionEnded;
        return Task.CompletedTask;
    }

    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        try
        {
            var session = e.SessionInfo;
            if (Plugin.Instance?.Configuration.ResetGuideOnSessionEnd == false || session is null
                || session.UserId == Guid.Empty || string.IsNullOrEmpty(session.DeviceId)
                || !PlayerService.IsNativeGuideClient(session.Client)) return;
            // The app can hold a second session for the same device (token vs. connected socket).
            // Only reset when no other session of that TV is still running.
            if (sessions.Sessions.Any(s => s.Id != session.Id && s.UserId == session.UserId
                && string.Equals(s.DeviceId, session.DeviceId, StringComparison.Ordinal) && s.IsActive)) return;
            if (scopes.GetSelection(session.UserId, session.DeviceId) is not { } selection) return;
            scopes.ClearSelection(session.UserId, session.DeviceId, selection);
            logger.LogInformation("TV guide for user {UserId}, device {DeviceId} returned to all channels (app session ended).", session.UserId, session.DeviceId);
        }
        catch (Exception error)
        { logger.LogWarning(error, "Could not reset the TV guide after a session ended."); }
    }
}
