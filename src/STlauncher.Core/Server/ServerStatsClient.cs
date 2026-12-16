using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace STlauncher.Core.Server;

public enum ServerStatsOrigin
{
    /// <summary>No collector configured, and nothing cached.</summary>
    None,

    Remote,

    /// <summary>Previously downloaded copy, used when the collector is unreachable.</summary>
    Cache
}

public sealed record ServerStatsResult(ServerStatsSnapshot? Snapshot, ServerStatsOrigin Origin, string? Error);

/// <summary>
/// Reads the JSON published by the monitoring collector. The address is configurable -
/// and can come from the catalog - so the collector can be moved or replaced without
/// releasing a new launcher.
/// </summary>
public sealed class ServerStatsClient
{
    public const string CacheFileName = "server-stats.json";

    private readonly HttpClient _http;
    private readonly LauncherPaths _paths;
    private readonly ILogger<ServerStatsClient>? _logger;

    public ServerStatsClient(HttpClient http, LauncherPaths paths, ILogger<ServerStatsClient>? logger = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger;
    }

    /// <summary>Collector address. Empty disables the remote source entirely.</summary>
    public string? StatsUrl { get; set; }

    /// <summary>
    /// The same collector through the owner's server, for players whose provider cuts
    /// workers.dev; asked when <see cref="StatsUrl"/> does not answer. Null: no second way.
    /// </summary>
    public string? FallbackUrl { get; set; }

    /// <summary>
    /// The collector through the owner's server: its address with the collector's own host
    /// swapped for <paramref name="mirrorRoot"/> + "stats/". Null for any other collector,
    /// which the server does not carry.
    /// </summary>
    public static string? MirrorOf(string? statsUrl, string collectorRoot, string mirrorRoot)
    {
        if (string.IsNullOrWhiteSpace(statsUrl) ||
            !statsUrl.StartsWith(collectorRoot, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return mirrorRoot.TrimEnd('/') + "/stats/" + statsUrl[collectorRoot.Length..].TrimStart('/');
    }

    public string CachePath
    {
        get
        {
            var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(StatsUrl ?? ""));
            return Path.Combine(_paths.Meta, $"server-stats-{Convert.ToHexString(key)[..24]}.json");
        }
    }

    public bool IsConfigured => IsHttpUrl(StatsUrl);

    public async Task<ServerStatsResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return new ServerStatsResult(null, ServerStatsOrigin.None, null);
        }

        var path = CachePath;
        string? error = null;

        foreach (var url in new[] { StatsUrl!, FallbackUrl })
        {
            if (!IsHttpUrl(url) || cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            try
            {
                // The launcher blocks nothing on this, but a collector that stops responding
                // must not leave the request hanging for the whole HttpClient timeout.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));

                var json = await _http.GetStringAsync(url!, timeout.Token).ConfigureAwait(false);
                var snapshot = ServerStatsSnapshot.Parse(json);

                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    Directory.CreateDirectory(_paths.Meta);
                    AtomicFile.WriteAllText(path, json);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.LogWarning(ex, "Cannot cache server stats.");
                }

                return new ServerStatsResult(snapshot, ServerStatsOrigin.Remote, null);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to load server stats from {Url}.", url);
                error ??= ex.Message;
            }
        }

        // Offline, or the collector is down: yesterday's numbers beat an empty page, and
        // the caller can tell the difference from the origin.
        cancellationToken.ThrowIfCancellationRequested();
        var cached = ReadCache(path);

        return cached is not null
            ? new ServerStatsResult(cached, ServerStatsOrigin.Cache, error)
            : new ServerStatsResult(null, ServerStatsOrigin.None, error);
    }

    public ServerStatsSnapshot? ReadCache() => ReadCache(CachePath);

    private ServerStatsSnapshot? ReadCache(string path)
    {
        try
        {
            return File.Exists(path) ? ServerStatsSnapshot.Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to read cached server stats.");
            return null;
        }
    }

    public static bool IsHttpUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
           (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
