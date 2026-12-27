using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// Jellyfin streams video to anyone who knows an item's id, without a login, and some apps rely on
/// that by not sending theirs. For friends' media that is too open: a friend's user could drop
/// their login and fetch what they are otherwise refused.
///
/// Every app first asks how to play an item, logged in. That is remembered here, so the stream
/// request that follows can be tied to that user: by the play session id Jellyfin gave them, or by
/// coming from the same place. In memory only; after a restart, pressing play again renews it.
/// </summary>
public class PlaybackGrants
{
    /// <summary>How long after its last use a grant still counts, so a long pause doesn't stop a movie.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(12);

    private const int MaxKept = 10000;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    /// <summary>
    /// Where a request came from. Includes what proxies add, since behind a tunnel every request
    /// has the same network address. Only ever compared with another request's.
    /// </summary>
    public static string CallerOf(HttpContext context)
    {
        var headers = context.Request.Headers;
        return context.Connection.RemoteIpAddress + "|" + headers["Cf-Connecting-IP"] + "|" + headers["X-Forwarded-For"];
    }

    /// <summary>A user of this server was told how to play this item.</summary>
    public void Allow(Guid itemId, Viewer viewer, string? playSessionId, string caller, DateTimeOffset now)
    {
        Prune(now);
        _grants[CallerKey(itemId, caller)] = new Grant(viewer, now);
        if (!string.IsNullOrEmpty(playSessionId))
        {
            _grants[SessionKey(itemId, playSessionId)] = new Grant(viewer, now);
        }
    }

    /// <summary>Whose playback a request without a login belongs to, if anyone's.</summary>
    public Viewer? Use(Guid itemId, string? playSessionId, string caller, DateTimeOffset now) =>
        (string.IsNullOrEmpty(playSessionId) ? null : Touch(SessionKey(itemId, playSessionId), now))
        ?? Touch(CallerKey(itemId, caller), now);

    private static string SessionKey(Guid itemId, string playSessionId) => itemId.ToString("N") + "/session/" + playSessionId;

    private static string CallerKey(Guid itemId, string caller) => itemId.ToString("N") + "/from/" + caller;

    private Viewer? Touch(string key, DateTimeOffset now)
    {
        if (!_grants.TryGetValue(key, out var grant) || now - grant.LastUsed > KeepFor)
        {
            return null;
        }

        _grants.TryUpdate(key, grant with { LastUsed = now }, grant);
        return grant.Viewer;
    }

    private void Prune(DateTimeOffset now)
    {
        if (_grants.Count < MaxKept && now - _lastPrune < PruneInterval)
        {
            return;
        }

        _lastPrune = now;
        foreach (var entry in _grants.Where(g => now - g.Value.LastUsed > KeepFor).ToList())
        {
            _grants.TryRemove(entry.Key, out _);
        }

        // Still full: drop the ones used longest ago.
        foreach (var entry in _grants.OrderBy(g => g.Value.LastUsed).Take(Math.Max(0, _grants.Count - (MaxKept * 9 / 10))).ToList())
        {
            _grants.TryRemove(entry.Key, out _);
        }
    }

    private sealed record Grant(Viewer Viewer, DateTimeOffset LastUsed);
}

/// <summary>Who is watching and with which app, as far as known. No user for an API key.</summary>
public sealed record Viewer(Guid UserId, string? App)
{
    /// <summary>A device on your own network that sent no login.</summary>
    public static readonly Viewer AtHome = new(Guid.Empty, null);

    /// <summary>Who a request is logged in as, or null without a login.</summary>
    public static Viewer? From(ClaimsPrincipal user) =>
        ReshareRules.TryGetUserId(user, out var userId) ? new Viewer(userId, user.FindFirst("Jellyfin-Client")?.Value) : null;
}
