namespace SpheneShared.Utils;

/// <summary>
/// Shared Redis keys for online-presence tracking. The "UID:" keys carry the
/// character ident per user with a short TTL refreshed by client heartbeats.
/// The sorted set mirrors membership: each entry's score is its expiry
/// timestamp (unix seconds), so readers prune + count in O(log n) instead of
/// scanning the whole keyspace.
/// </summary>
public static class OnlinePresence
{
    public const string OnlineUidsKey = "OnlineUids";
    public const string UidKeyPrefix = "UID:";

    /// <summary>Score window kept slightly above the UID key TTL (60s) so a
    /// live heartbeat is never pruned before its key expires.</summary>
    public const double PresenceScoreLifetimeSeconds = 70;
}
