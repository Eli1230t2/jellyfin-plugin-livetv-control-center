using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.LiveTvGroups.Services;

/// <summary>
/// In-memory record of when each TV picked a group and last used the guide. It decides whether
/// navigation signals (home screen, Control Center main screen) may return the guide to all channels.
/// </summary>
public sealed class NativeGuideActivity
{
    /// <summary>Navigation right after a group was picked belongs to that pick, not to leaving the guide.</summary>
    public static readonly TimeSpan SelectionGrace = TimeSpan.FromMinutes(5);

    private readonly object _lock = new();
    private readonly Dictionary<(Guid UserId, string DeviceId), State> _states = [];
    private readonly TimeProvider _clock;

    public NativeGuideActivity() : this(TimeProvider.System) { }

    public NativeGuideActivity(TimeProvider clock) => _clock = clock;

    private sealed class State
    {
        public DateTimeOffset SelectedAt;
        public DateTimeOffset LastUse;
        public bool GuideUsed;
    }

    /// <summary>A group was picked for this TV.</summary>
    public void Selected(Guid userId, string deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (_states.Count >= 4096) _states.Clear();
            _states[(userId, deviceId)] = new State { SelectedAt = now, LastUse = now };
        }
    }

    /// <summary>The TV loaded the filtered channel list.</summary>
    public void GuideUsed(Guid userId, string deviceId)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            if (!_states.TryGetValue((userId, deviceId), out var state))
            {
                // Unknown after a server restart: treat the pick as old.
                state = new State { SelectedAt = DateTimeOffset.MinValue };
                _states[(userId, deviceId)] = state;
            }
            state.LastUse = now;
            state.GuideUsed = true;
        }
    }

    /// <summary>True when the guide was not used for longer than <paramref name="idle"/>.</summary>
    public bool IsIdle(Guid userId, string deviceId, TimeSpan idle)
    {
        if (idle <= TimeSpan.Zero) return false;
        lock (_lock)
        {
            return _states.TryGetValue((userId, deviceId), out var state) && _clock.GetUtcNow() - state.LastUse > idle;
        }
    }

    /// <summary>
    /// True once the guide was used after the pick, or the pick is older than the grace period.
    /// This keeps the "pick a group, then go to Live TV" path working while going back afterwards resets.
    /// </summary>
    public bool MayResetOnNavigation(Guid userId, string deviceId)
    {
        lock (_lock)
        {
            return !_states.TryGetValue((userId, deviceId), out var state)
                || state.GuideUsed || _clock.GetUtcNow() - state.SelectedAt > SelectionGrace;
        }
    }

    /// <summary>The selection was cleared.</summary>
    public void Forget(Guid userId, string deviceId)
    {
        lock (_lock) _states.Remove((userId, deviceId));
    }
}
