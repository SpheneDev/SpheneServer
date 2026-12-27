namespace SpheneShared.Utils;

/// <summary>
/// Shared Redis keys for online presence. "UID:" keys carry character ident with heartbeat-refreshed TTL;
/// the sorted set mirrors membership (score = expiry), so readers prune + count in O(log n).
/// </summary>
public static class OnlinePresence
{
    public const string OnlineUidsKey = "OnlineUids";
    public const string UidKeyPrefix = "UID:";

    /// <summary>Score window kept slightly above the UID key TTL (60s) so a
    /// live heartbeat is never pruned before its key expires.</summary>
    public const double PresenceScoreLifetimeSeconds = 70;
}
