using System;

namespace STlauncher.Core.Server;

/// <summary>A dated observation, never proof that the player can connect right now.</summary>
public sealed record RecentPlayerCount(int Online, DateTimeOffset At)
{
    // The collector and the launcher normally sample every five minutes.
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(6);

    public static RecentPlayerCount? Find(string address, DateTimeOffset now,
        ServerHistoryStore? history, ServerStatsSnapshot? monitoring)
    {
        var cutoff = now - Lifetime;
        var local = history?.LatestFor(address, now);
        if (monitoring?.Server is { IsOnline: true, Online: >= 0 } server &&
            monitoring.Matches(address) && monitoring.UpdatedAt is { } at &&
            at > cutoff && at <= now && (local is null || at > local.Time))
        {
            return new RecentPlayerCount(server.Online.Value, at);
        }

        return local is not null && local.Time > cutoff ? new RecentPlayerCount(local.Online, local.Time) : null;
    }
}
