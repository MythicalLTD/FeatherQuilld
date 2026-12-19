using FeatherQuilld.Plugins.Events;
using System.Collections.Concurrent;

namespace FeatherQuilld.Utils.WebSpaces;

/// <summary>
/// Tracks live console permission overrides and revocation cutoffs for WebSpace users,
/// and ends their SFTP/FTP sessions when their access changes.
/// Panel calls deauthorize / push-permissions after subuser CRUD.
/// </summary>
public sealed class WebSpaceUserAccessService
{
    private readonly ConcurrentDictionary<string, AccessState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly IEventBus _events;

    public WebSpaceUserAccessService(IEventBus? events = null)
    {
        _events = events.OrNoOp();
    }

    private static string Key(Guid userUuid, Guid webspaceUuid) =>
        $"{userUuid:D}:{webspaceUuid:D}";

    /// <summary>
    /// Token for a file session of the user on the WebSpace. It is cancelled when their
    /// access changes: file permissions are fixed at login, so the session has to log in again.
    /// </summary>
    public CancellationToken GetSessionToken(Guid userUuid, Guid webspaceUuid) =>
        _sessions.GetOrAdd(Key(userUuid, webspaceUuid), _ => new CancellationTokenSource()).Token;

    /// <summary>
    /// Same for a panel login result. Extra SFTP accounts are not panel users and get a token
    /// that is never cancelled.
    /// </summary>
    public CancellationToken GetSessionToken(string? user, string? webspace) =>
        Guid.TryParse(user, out var userUuid) && Guid.TryParse(webspace, out var webspaceUuid)
            ? GetSessionToken(userUuid, webspaceUuid)
            : CancellationToken.None;

    private void EndSessions(string key)
    {
        if (!_sessions.TryRemove(key, out var cts))
            return;
        try { cts.Cancel(); } catch (AggregateException) { /* a session failed to close; the others still did */ }
    }

    public void Deauthorize(Guid userUuid, IEnumerable<Guid> webspaceUuids)
    {
        var list = webspaceUuids as IReadOnlyList<Guid> ?? webspaceUuids.ToList();
        _events.WithHooks(
            new AccessDeauthorizeBeforeEvent { UserUuid = userUuid, WebSpaceUuids = list },
            err => new AccessDeauthorizeAfterEvent
            {
                UserUuid = userUuid,
                WebSpaceUuids = list,
                Error = err,
            },
            () =>
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var ws in list)
                {
                    var key = Key(userUuid, ws);
                    _states.AddOrUpdate(
                        key,
                        _ => new AccessState(now, now, Array.Empty<string>(), Revoked: true),
                        (_, existing) => existing with
                        {
                            RevokedAt = now,
                            PermissionsUpdatedAt = now,
                            Revoked = true,
                            Permissions = Array.Empty<string>(),
                        });
                    EndSessions(key);
                }
            });
    }

    public void SetPermissions(Guid userUuid, Guid webspaceUuid, IReadOnlyList<string> permissions) =>
        _events.WithHooks(
            new AccessSetPermissionsBeforeEvent
            {
                UserUuid = userUuid,
                WebSpaceUuid = webspaceUuid,
                Permissions = permissions,
            },
            err => new AccessSetPermissionsAfterEvent
            {
                UserUuid = userUuid,
                WebSpaceUuid = webspaceUuid,
                Error = err,
            },
            () =>
            {
                var now = DateTimeOffset.UtcNow;
                var key = Key(userUuid, webspaceUuid);
                _states.AddOrUpdate(
                    key,
                    _ => new AccessState(null, now, permissions.ToArray(), Revoked: false),
                    (_, existing) => existing with
                    {
                        Permissions = permissions.ToArray(),
                        PermissionsUpdatedAt = now,
                        Revoked = false,
                        RevokedAt = null,
                    });
                EndSessions(key);
            });

    public bool IsJwtRevoked(Guid userUuid, Guid webspaceUuid, long jwtIatUnix)
    {
        if (!_states.TryGetValue(Key(userUuid, webspaceUuid), out var state))
            return false;

        if (state.Revoked && state.RevokedAt is not null && jwtIatUnix <= state.RevokedAt.Value.ToUnixTimeSeconds())
            return true;

        // Permission push also invalidates older tokens so clients re-auth with new claims.
        if (state.PermissionsUpdatedAt is not null
            && jwtIatUnix < state.PermissionsUpdatedAt.Value.ToUnixTimeSeconds())
            return true;

        return false;
    }

    public IReadOnlyList<string>? GetLivePermissions(Guid userUuid, Guid webspaceUuid)
    {
        if (!_states.TryGetValue(Key(userUuid, webspaceUuid), out var state) || state.Revoked)
            return null;

        return state.Permissions;
    }

    private sealed record AccessState(
        DateTimeOffset? RevokedAt,
        DateTimeOffset? PermissionsUpdatedAt,
        IReadOnlyList<string> Permissions,
        bool Revoked);
}
