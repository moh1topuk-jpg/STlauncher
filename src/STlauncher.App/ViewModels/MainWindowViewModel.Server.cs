using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STlauncher.App.Services;
using STlauncher.Core.Server;

namespace STlauncher.App.ViewModels;

/// <summary>How much history the monitoring chart shows.</summary>
public enum MonitoringRange
{
    Day,
    Week
}

/// <summary>
/// One column of the chart. <see cref="HasData"/> separates "nobody was online" from
/// "the launcher was not running", which are drawn differently on purpose.
/// </summary>
public sealed record ServerChartBar(double Height, bool HasData, string Tooltip)
{
    /// <summary>The reading as a share of the tallest one in the window, for a chart of any size.</summary>
    public double Fraction => Math.Clamp(Height / MainWindowViewModel.ChartHeight, 0, 1);
}

public partial class MainWindowViewModel
{
    /// <summary>Pixel height of the plot area. Bars are scaled into it.</summary>
    internal const double ChartHeight = 150;

    /// <summary>The build's last run, for the main screen.</summary>
    public string LastPlayedLabel => SelectedInstance?.LastPlayedAt is { } at
        ? Localize("Game_LastPlayed", "Last played {0}", FriendlyTime(at))
        : Localize("Game_NeverPlayed", "Not started yet");

    /// <summary>Whether the build is kept in step with the catalog, in one line.</summary>
    public string BuildStateLabel => IsBuildSyncBusy
        ? Localize("Game_StateSyncing", "Checking mods against the catalog…")
        : IsCatalogInstance
            ? Localize("Game_StateSynced", "Mods match the catalog")
            : Localize("Game_StateOwn", "Your own build - the catalog leaves it alone");

    /// <summary>"Peak: 71 · Record: 84" under the online count on the main screen; the peak alone when they agree.</summary>
    [ObservableProperty]
    private string _serverPeakLine = string.Empty;

    /// <summary>The all-time record: the collector's when it has one, the launcher's own otherwise.</summary>
    private (int Online, DateTimeOffset? At)? BestRecord()
    {
        var remote = CurrentSummary?.Peak;
        var local = _serverHistory?.GetRecord(ServerAddress);

        if (remote is { } r && (local is null || r >= local.Online))
        {
            return (r, CurrentSummary?.PeakAt);
        }

        return local is null ? null : (local.Online, local.Time);
    }

    private void RefreshRecordLine()
    {
        var record = BestRecord();
        var peakValue = _serverHistory?.GetSummary(ServerAddress, TimeSpan.FromDays(14)).Peak ?? 0;

        ServerPeakLine = record is { } best && best.Online > peakValue
            ? (ServerPeak.Length > 0 ? ServerPeak + " · " : string.Empty) + Localize("Server_Record", "Record: {0}", best.Online)
            : ServerPeak;

        // The tile on the server page: the collector's record when it has one, else ours.
        if (CurrentSummary?.Peak is null && record is { } own)
        {
            ServerRecordValue = own.Online.ToString(CultureInfo.CurrentCulture);
            ServerRecordCaption = own.At is { } at ? at.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture) : string.Empty;
        }
    }

    /// <summary>"33 online on Showtime" for the small card on the main screen.</summary>
    public string OnlineNowLabel => ServerResponded switch
    {
        true => Localize("Game_OnlineNow", "{0} online on {1}", ServerOnlineValue, ServerName),
        _ => ServerTileLine
    };

    /// <summary>"Online over 24 hours" / "over 7 days", above the chart.</summary>
    public string ChartTitle => MonitoringRange == MonitoringRange.Week
        ? Localize("Server_ChartWeek", "Online over 7 days")
        : Localize("Server_ChartDay", "Online over 24 hours");

    /// <summary>Puts the address on the clipboard, for a friend or another launcher.</summary>
    [RelayCommand]
    private async Task CopyServerAddressAsync()
    {
        try
        {
            var clipboard = Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: { } window }
                ? window.Clipboard
                : null;

            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(ServerAddress);
                Status = Localize("Server_AddressCopied", "Address copied: {0}", ServerAddress);
            }
        }
        catch (Exception ex)
        {
            Status = Localize("Error_Ui", "Something went wrong: {0}", ex.Message);
        }
    }

    partial void OnServerOnlineValueChanged(string value)
    {
        OnPropertyChanged(nameof(OnlineNowLabel));
        OnPropertyChanged(nameof(ServerTileLine));
    }

    partial void OnIsBuildSyncBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRepairBuild));
        OnPropertyChanged(nameof(BuildStateLabel));
        OnPropertyChanged(nameof(ShowLaunchProgress));
    }

    private static string FriendlyTime(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var today = DateTimeOffset.Now.Date;

        if (local.Date == today)
        {
            return Localize("Time_Today", "today at {0:HH:mm}", local);
        }

        if (local.Date == today.AddDays(-1))
        {
            return Localize("Time_Yesterday", "yesterday at {0:HH:mm}", local);
        }

        return local.ToString("dd.MM.yyyy HH:mm", CultureInfo.CurrentCulture);
    }

    /// <summary>Visible even when it is the lowest bar of the window.</summary>
    private const double MinimumBarHeight = 3;

    private ServerHistoryStore _serverHistory = null!;
    private DispatcherTimer? _serverTimer;
    private readonly SemaphoreSlim _historyWrites = new(1, 1);

    /// <summary>Statistics published by the collector. Null until one is configured and reachable.</summary>
    private ServerStatsSnapshot? _remoteStats;
    private readonly ServerStatusProbe _statusProbe;
    private CancellationTokenSource? _statusRequest;
    private IDisposable? _statusRetry;
    private IDisposable? _readingExpiry;
    private int _retrySeconds = 30;
    private CancellationTokenSource? _statsRequest;
    private ServerStatsSummary? CurrentSummary => _remoteStats?.SummaryFor(ServerAddress, MaxStatsAge, DateTimeOffset.Now);

    private ServerStatsOrigin _remoteStatsOrigin = ServerStatsOrigin.None;

    /// <summary>
    /// How stale published statistics may be before the launcher stops trusting them.
    /// A collector that died three days ago must not keep a frozen chart on screen.
    /// </summary>
    private static readonly TimeSpan MaxStatsAge = TimeSpan.FromHours(6);

    [ObservableProperty]
    private string _serverName = ServerDefaults.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerBadge))]
    private string _serverAddress = ServerDefaults.Address;

    /// <summary>Only third-party servers supply their own badge. They never set the app icon.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerBadge))]
    private Bitmap? _serverIcon;

    private bool IsShowTimeServer => string.Equals(
        SplitAddress(ServerAddress).Host.TrimEnd('.'), ServerDefaults.Address, StringComparison.OrdinalIgnoreCase);

    public Bitmap ServerBadge => !IsShowTimeServer && ServerIcon is { } icon ? icon : Artwork.Logo;

    [ObservableProperty]
    private string _serverMotd = string.Empty;

    [ObservableProperty]
    private string _serverPlayers = string.Empty;

    [ObservableProperty]
    private string _serverVersion = string.Empty;

    // null until this address has answered or timed out. A periodic refresh keeps the last result.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerOnline))]
    [NotifyPropertyChangedFor(nameof(IsServerOffline))]
    [NotifyPropertyChangedFor(nameof(IsServerPending))]
    [NotifyPropertyChangedFor(nameof(OnlineNowLabel))]
    [NotifyPropertyChangedFor(nameof(ServerTileLine))]
    private bool? _serverResponded;

    public bool IsServerOnline => ServerResponded == true;
    public bool IsServerOffline => ServerResponded == false && !IsServerStatusBusy && !HasRecentCount;
    public bool IsServerPending => !IsServerOnline && !IsServerOffline && !HasRecentCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsServerOffline))]
    [NotifyPropertyChangedFor(nameof(IsServerPending))]
    [NotifyPropertyChangedFor(nameof(ServerTileLine))]
    [NotifyPropertyChangedFor(nameof(OnlineNowLabel))]
    private bool _isServerStatusBusy;

    private RecentPlayerCount? _recentCount;
    public bool HasRecentCount => _recentCount is not null;
    public string DisplayedOnline => _recentCount?.Online.ToString(CultureInfo.CurrentCulture) ?? ServerOnlineValue;
    public string DisplayedOnlineCaption => _recentCount is { } reading
        ? Localize("Server_MeasuredAt", "At {0:HH:mm}", reading.At.ToLocalTime())
        : ServerOnlineCaption;

    private void RefreshRecentCount()
    {
        var now = DateTimeOffset.Now;
        var latest = IsServerOnline ? null : RecentPlayerCount.Find(ServerAddress, now, _serverHistory, _remoteStats);
        if (_recentCount == latest) return;

        _readingExpiry?.Dispose();
        _recentCount = latest;
        _readingExpiry = latest is null ? null : DispatcherTimer.RunOnce(
            ExpireRecentCount, latest.At + RecentPlayerCount.Lifetime - now);
        OnPropertyChanged(nameof(HasRecentCount));
        OnPropertyChanged(nameof(DisplayedOnline));
        OnPropertyChanged(nameof(DisplayedOnlineCaption));
        OnPropertyChanged(nameof(IsServerPending));
        OnPropertyChanged(nameof(IsServerOffline));
        OnPropertyChanged(nameof(ServerTileLine));
        OnPropertyChanged(nameof(OnlineNowLabel));
    }

    private void ExpireRecentCount()
    {
        RefreshRecentCount();
        // The collector's five-minute cycle need not line up with the launcher's timer.
        if (!IsServerOnline && !HasRecentCount) _ = RefreshServerStatsAsync();
    }

    partial void OnServerRespondedChanged(bool? value) => RefreshRecentCount();

    // The regular five-minute timer still owns the chart and the remote collector.
    // A network hiccup should not leave the status badge stale for that entire interval.
    private void ScheduleStatusRetry()
    {
        _statusRetry = DispatcherTimer.RunOnce(() =>
        {
            _statusRetry = null;
            _ = RefreshServerStatusAsync();
        }, TimeSpan.FromSeconds(_retrySeconds));
        _retrySeconds = Math.Min(_retrySeconds * 2, 120);
    }

    /// <summary>Reminder that the server button connects straight to the server.</summary>
    public string ServerJoinHint
        => Localize("Game_ServerJoinHint", "Play on server connects you to {0}", ServerAddress);

    // ===================== Monitoring =====================

    public ObservableCollection<ServerChartBar> ServerChartBars { get; } = new();

    /// <summary>True once there is at least one reading in the selected window.</summary>
    [ObservableProperty]
    private bool _hasServerHistory;

    [ObservableProperty]
    private string _serverAverage = string.Empty;

    [ObservableProperty]
    private string _serverPeak = string.Empty;

    [ObservableProperty]
    private string _serverMonitoringNote = string.Empty;

    /// <summary>Top of the vertical axis, so the bars can be read as numbers.</summary>
    [ObservableProperty]
    private string _chartTopLabel = string.Empty;

    [ObservableProperty]
    private string _chartStartLabel = string.Empty;

    [ObservableProperty]
    private string _chartEndLabel = string.Empty;

    [ObservableProperty]
    private MonitoringRange _monitoringRange = MonitoringRange.Day;

    /// <summary>Figures the monitoring site computes; no amount of local sampling produces them.</summary>
    [ObservableProperty]
    private string _serverAverageWeek = string.Empty;

    [ObservableProperty]
    private string _serverRecord = string.Empty;

    [ObservableProperty]
    private string _serverUptime = string.Empty;

    [ObservableProperty]
    private string _serverRank = string.Empty;

    [ObservableProperty]
    private bool _hasServerSummary;

    // Bare numbers for the metric tiles, where the caption is drawn separately from the
    // value. The sentence-shaped properties above stay for tooltips and the status line.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedOnline))]
    private string _serverOnlineValue = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedOnlineCaption))]
    private string _serverOnlineCaption = string.Empty;

    [ObservableProperty]
    private string _serverAverageWeekValue = "—";

    [ObservableProperty]
    private string _serverRecordValue = "—";

    [ObservableProperty]
    private string _serverRecordCaption = string.Empty;

    [ObservableProperty]
    private string _serverUptimeValue = "—";

    [ObservableProperty]
    private string _serverRankValue = "—";

    /// <summary>Says where the chart came from, so nobody has to guess.</summary>
    [ObservableProperty]
    private string _serverStatsSource = string.Empty;

    /// <summary>"Launcher users: 42 today, 180 this week", for the owner, in the developer section.</summary>
    public string LauncherUsageLabel => _remoteStats?.HasFreshUsage(MaxStatsAge, DateTimeOffset.Now) == true && _remoteStats.Launcher is { HasAnything: true } usage
        ? Localize(
            "Settings_UsageNumbers",
            "Installations: {0} over 24 hours · {1} over 7 days · launches over 24 hours: {2}",
            usage.UsersToday?.ToString(CultureInfo.CurrentCulture) ?? "—",
            usage.UsersWeek?.ToString(CultureInfo.CurrentCulture) ?? "—",
            usage.LaunchesToday?.ToString(CultureInfo.CurrentCulture) ?? "—")
          + UpdateOutcomesLabel(usage)
        : Localize("Settings_UsageNumbersNone", "The collector does not publish launcher usage yet (see docs/monitoring.md).");

    /// <summary>
    /// What update checks ran into over the week, one line per outcome. "fail:github=Blocked"
    /// with a count next to it is the answer to "why do some players not get updates".
    /// </summary>
    private string UpdateOutcomesLabel(ServerStatsLauncher usage)
    {
        if (usage.Updates.Count == 0)
        {
            return string.Empty;
        }

        var lines = usage.Updates
            .Where(o => !string.IsNullOrWhiteSpace(o.Outcome))
            .Take(12)
            .Select(o => $"  {o.Outcome}: {o.Count}");

        return "\n" + Localize("Settings_UpdateOutcomes", "Update checks over 7 days:") + "\n" + string.Join("\n", lines);
    }

    /// <summary>
    /// Manual collector address from the developer section. The catalog normally supplies
    /// it; this is the escape hatch for testing a collector before publishing it.
    /// </summary>
    [ObservableProperty]
    private string _serverStatsUrl = string.Empty;

    partial void OnServerStatsUrlChanged(string value)
    {
        PersistSettings();
        ApplyServerStatsUrl(_catalogStatsUrl);
    }

    /// <summary>Last address the catalog published, remembered so the override can fall back to it.</summary>
    private string? _catalogStatsUrl;

    public bool IsDayRange => MonitoringRange == MonitoringRange.Day;

    public bool IsWeekRange => MonitoringRange == MonitoringRange.Week;

    partial void OnMonitoringRangeChanged(MonitoringRange value)
    {
        OnPropertyChanged(nameof(IsDayRange));
        OnPropertyChanged(nameof(IsWeekRange));
        OnPropertyChanged(nameof(ChartTitle));
        RefreshServerHistory();
    }

    [RelayCommand]
    private void SelectMonitoringRange(string? range)
        => MonitoringRange = string.Equals(range, "Week", StringComparison.OrdinalIgnoreCase)
            ? MonitoringRange.Week
            : MonitoringRange.Day;

    private static TimeSpan RangeWindow(MonitoringRange range)
        => range == MonitoringRange.Week ? TimeSpan.FromDays(7) : TimeSpan.FromHours(24);

    /// <summary>
    /// One bar per hour for a day, one per six hours for a week. Fixed counts keep the
    /// chart readable: the old version drew a bar per hour over three days, which was 73
    /// four-pixel columns of which a fresh installation could fill three.
    /// </summary>
    private static int RangeBuckets(MonitoringRange range) => range == MonitoringRange.Week ? 28 : 24;

    private static string BucketFormat(MonitoringRange range) => range == MonitoringRange.Week ? "dd.MM HH:mm" : "HH:mm";

    internal void WarmUpServerStatus(AppSettings settings)
    {
        var address = string.IsNullOrWhiteSpace(settings.SelectedInstanceId) || string.IsNullOrWhiteSpace(settings.ServerAddress)
            ? ServerDefaults.Address
            : settings.ServerAddress;
        var (host, port) = SplitAddress(address);
        _statusProbe.WarmUp(host, port);
    }

    private void StartServerMonitoring(ServerHistoryStore history)
    {
        _serverHistory = history;
        RefreshServerHistory();

        if (ServerResponded is null) _ = RefreshServerStatusAsync();
        _ = RefreshServerStatsAsync();

        _serverTimer?.Stop();

        // Five minutes: often enough that a day chart fills in visibly while the launcher
        // is open, rare enough to be invisible to the server.
        _serverTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _serverTimer.Tick += (_, _) =>
        {
            RefreshServerHistory();
            OnPropertyChanged(nameof(LauncherUsageLabel));
            _ = RefreshServerStatusAsync();
            _ = RefreshServerStatsAsync();
        };
        _serverTimer.Start();
    }

    /// <summary>
    /// Reads the statistics published by the collector. Everything about it is optional:
    /// with no collector configured, or none reachable, the chart falls back to the
    /// samples this launcher took itself.
    /// </summary>
    private async Task RefreshServerStatsAsync()
    {
        if (!_stats.IsConfigured || _statsRequest != null || IsMovingData)
        {
            return;
        }

        using var request = new CancellationTokenSource();
        _statsRequest = request;
        try
        {
            // A fresh observation can be displayed while both network routes are still pending.
            if (_remoteStats is null && !IsServerOnline)
            {
                var cached = await Task.Run(_stats.ReadCache);
                if (request != _statsRequest || IsMovingData) return;
                if (RecentPlayerCount.Find(ServerAddress, DateTimeOffset.Now, null, cached) is not null)
                {
                    _remoteStats = cached;
                    _remoteStatsOrigin = ServerStatsOrigin.Cache;
                    RefreshRecentCount();
                }
            }

            var result = await _stats.LoadAsync(request.Token);
            if (request != _statsRequest) return;

            if (result.Snapshot is null)
            {
                if (result.Error is not null)
                {
                    AppendConsole($"[stats] {result.Error}");
                }

                return;
            }

            _remoteStats = result.Snapshot;
            _remoteStatsOrigin = result.Origin;
            RefreshServerHistory();
            OnPropertyChanged(nameof(LauncherUsageLabel));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppendConsole($"[stats] {ex.Message}");
        }
        finally
        {
            if (_statsRequest == request) _statsRequest = null;
        }
    }

    /// <summary>
    /// Points the stats client at the collector the catalog publishes, falling back to
    /// the address set by hand in the developer section.
    /// </summary>
    public void ApplyServerStatsUrl(string? fromCatalog)
    {
        _catalogStatsUrl = fromCatalog;

        // A hand-entered address wins: it exists precisely to try a collector the
        // catalog does not know about yet.
        var url = string.IsNullOrWhiteSpace(ServerStatsUrl) ? fromCatalog : ServerStatsUrl;

        if (string.Equals(url, _stats.StatsUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _statsRequest?.Cancel();
        _statsRequest = null;
        _stats.StatsUrl = url;
        _stats.FallbackUrl = ServerStatsClient.MirrorOf(url, AppSettings.DefaultStatsCollector, AppSettings.SecondMirrorUrl);
        _remoteStats = null;
        _remoteStatsOrigin = ServerStatsOrigin.None;
        OnPropertyChanged(nameof(LauncherUsageLabel));
        if (_serverHistory != null)
        {
            RefreshServerHistory();
            _ = RefreshServerStatsAsync();
        }
    }

    [RelayCommand]
    private async Task RefreshServerStatusAsync()
    {
        if (IsServerStatusBusy || IsMovingData || string.IsNullOrWhiteSpace(ServerAddress))
        {
            return;
        }

        _statusRetry?.Dispose();
        _statusRetry = null;
        var address = ServerAddress;
        using var request = new CancellationTokenSource();
        _statusRequest = request;

        try
        {
            IsServerStatusBusy = true;

            // The first request can already be running behind the splash.
            var (host, port) = SplitAddress(address);
            var status = await _statusProbe.PingAsync(host, port, request.Token);
            if (_statusRequest != request || !string.Equals(ServerAddress, address, StringComparison.OrdinalIgnoreCase) || IsMovingData) return;

            if (status is null)
            {
                ServerResponded = false;
                ServerMotd = Localize("Server_Offline", "Direct check failed. Retrying automatically.");
                ServerPlayers = string.Empty;
                ServerVersion = string.Empty;
                ServerIcon = null;
                ServerOnlineValue = "—";
                ServerOnlineCaption = Localize("Server_OfflineTag", "No data");
                ScheduleStatusRetry();

                // Deliberately not recorded as "0 online": a failed ping means the server
                // was unreachable *from here*, and a chart cannot tell that apart from a
                // dropped connection. The gap is the honest answer.
                RefreshServerHistory();
                return;
            }

            _retrySeconds = 30;
            ServerMotd = status.Motd;
            ServerPlayers = !status.HasOnline ? "—" : Localize("Server_Players", "Players: {0} / {1}", status.Online, status.Max);
            ServerVersion = status.VersionName ?? string.Empty;
            ServerOnlineValue = status.HasOnline ? status.Online.ToString(CultureInfo.CurrentCulture) : "—";
            ServerOnlineCaption = Localize("Server_TileOnlineOf", "of {0} slots", status.Max);
            ServerResponded = true;
            ServerIcon = !IsShowTimeServer && status.Favicon is { Length: > 0 }
                ? CreateBitmap(status.Favicon)
                : null;

            if (status.HasOnline && _serverHistory is { } history)
            {
                // A switch can start the next ping while the previous file is being written.
                await _historyWrites.WaitAsync();
                try
                {
                    await Task.Run(() => history.Add(address, status.Online));
                }
                finally
                {
                    _historyWrites.Release();
                }
                if (_statusRequest != request || IsMovingData) return;
            }
            RefreshServerHistory();
        }
        catch (Exception ex)
        {
            AppendConsole($"[server] {ex.Message}");
        }
        finally
        {
            if (_statusRequest == request)
            {
                _statusRequest = null;
                IsServerStatusBusy = false;
            }
        }
    }

    /// <summary>
    /// Rebuilds the chart. Published statistics win when there are any: they cover the
    /// hours this launcher was closed, which is most of them. Local samples are the
    /// fallback for when no collector is configured or reachable.
    /// </summary>
    private void RefreshServerHistory()
    {
        RefreshRecentCount();
        ServerChartBars.Clear();

        var window = RangeWindow(MonitoringRange);
        var now = DateTimeOffset.Now;

        var remote = UsableRemoteRange(now);

        var buckets = remote is not null
            ? remote.ToBuckets()
            : _serverHistory?.GetBuckets(ServerAddress, window, RangeBuckets(MonitoringRange), now)
              ?? Array.Empty<ServerHistoryBucket>();

        var localSummary = _serverHistory is null || string.IsNullOrWhiteSpace(ServerAddress)
            ? (Average: 0d, Peak: 0, SampleCount: 0)
            : _serverHistory.GetSummary(ServerAddress, window, now);

        HasServerHistory = remote is not null || localSummary.SampleCount > 0;

        // Scale to the tallest bar of the window, never to zero.
        var scale = Math.Max(1, buckets.Count == 0 ? 0 : buckets.Max(b => b.Peak));
        var format = BucketFormat(MonitoringRange);

        foreach (var bucket in buckets)
        {
            if (!bucket.HasData)
            {
                ServerChartBars.Add(new ServerChartBar(0, false, string.Empty));
                continue;
            }

            var height = Math.Max(MinimumBarHeight, bucket.Average / scale * ChartHeight);

            ServerChartBars.Add(new ServerChartBar(
                height,
                true,
                Localize(
                    "Server_BarTooltip",
                    "{0} - {1} (peak {2})",
                    bucket.Start.ToLocalTime().ToString(format, CultureInfo.CurrentCulture),
                    bucket.Average.ToString("F0", CultureInfo.CurrentCulture),
                    bucket.Peak)));
        }

        ChartTopLabel = HasServerHistory ? scale.ToString(CultureInfo.CurrentCulture) : string.Empty;
        ChartStartLabel = (remote?.From ?? now - window).ToLocalTime().ToString(format, CultureInfo.CurrentCulture);
        ChartEndLabel = Localize("Server_Now", "now");

        // The window average always comes from what is drawn, so the number under the
        // chart and the chart itself can never disagree.
        var drawn = buckets.Where(b => b.HasData).ToList();

        ServerAverage = drawn.Count > 0
            ? Localize("Server_Average", "Average online: {0:F0}", drawn.Average(b => b.Average))
            : localSummary.SampleCount > 0
                ? Localize("Server_Average", "Average online: {0:F0}", localSummary.Average)
                : string.Empty;

        ServerPeak = drawn.Count > 0
            ? Localize("Server_Peak", "Peak: {0}", drawn.Max(b => b.Peak))
            : localSummary.SampleCount > 0
                ? Localize("Server_Peak", "Peak: {0}", localSummary.Peak)
                : string.Empty;

        ApplyStatsSummary();
        RefreshRecordLine();

        ServerMonitoringNote = remote is not null
            ? string.Empty
            : BuildMonitoringNote(localSummary.SampleCount, window);

        ServerStatsSource = remote is null
            ? (_stats.IsConfigured
                ? Localize("Server_SourceLocal", "Collector unavailable - showing this launcher's own samples.")
                : string.Empty)
            : _remoteStatsOrigin == ServerStatsOrigin.Cache
                ? Localize("Server_SourceCache", "Saved copy: the collector is unreachable right now.")
                : string.Empty;
    }

    /// <summary>
    /// The published range for the selected window, or null when there is nothing worth
    /// drawing: no collector, stale data, or a range with no readings at all.
    /// </summary>
    private ServerStatsRange? UsableRemoteRange(DateTimeOffset now)
    {
        if (_remoteStats is null || !_remoteStats.Matches(ServerAddress) || !_remoteStats.IsFresh(MaxStatsAge, now))
        {
            return null;
        }

        var range = _remoteStats.Range(MonitoringRange == MonitoringRange.Week ? "week" : "day");

        return range is not null && range.HasData ? range : null;
    }

    /// <summary>
    /// Shows the figures the monitoring site computes - average over a week, the all-time
    /// record, uptime, rank. They are the reason a fresh installation has something to
    /// look at before it has collected anything itself.
    /// </summary>
    private void ApplyStatsSummary()
    {
        var summary = CurrentSummary;

        if (summary is null || !summary.HasAnything)
        {
            HasServerSummary = false;
            ServerAverageWeek = string.Empty;
            ServerRecord = string.Empty;
            ServerUptime = string.Empty;
            ServerRank = string.Empty;
            ServerAverageWeekValue = "—";
            ServerRecordValue = "—";
            ServerRecordCaption = string.Empty;
            ServerUptimeValue = "—";
            ServerRankValue = "—";
            return;
        }

        HasServerSummary = true;

        ServerAverageWeekValue = summary.AverageWeek is { } averageValue ? averageValue.ToString("F0", CultureInfo.CurrentCulture) : "—";
        ServerRecordValue = summary.Peak is { } peakValue ? peakValue.ToString(CultureInfo.CurrentCulture) : "—";
        ServerRecordCaption = summary.PeakAt is { } peakAtValue
            ? peakAtValue.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture)
            : string.Empty;
        ServerUptimeValue = summary.Uptime is { } uptimeValue ? $"{uptimeValue:F0}%" : "—";
        ServerRankValue = summary.Rank is { } rankValue ? $"#{rankValue}" : "—";

        ServerAverageWeek = summary.AverageWeek is { } average
            ? Localize("Server_AverageWeek", "Average for the week: {0:F0}", average)
            : string.Empty;

        ServerRecord = summary.Peak is { } peak
            ? summary.PeakAt is { } peakAt
                ? Localize(
                    "Server_RecordAt",
                    "Record: {0} ({1})",
                    peak,
                    peakAt.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture))
                : Localize("Server_Record", "Record: {0}", peak)
            : string.Empty;

        ServerUptime = summary.Uptime is { } uptime
            ? Localize("Server_Uptime", "Uptime: {0:F0}%", uptime)
            : string.Empty;

        ServerRank = summary.Rank is { } rank
            ? Localize("Server_Rank", "Rank: #{0}", rank)
            : string.Empty;
    }

    /// <summary>
    /// Explains what the chart is showing instead of leaving an empty box. A launcher can
    /// only sample while it is open, so "few samples" is the normal state on day one.
    /// </summary>
    private string BuildMonitoringNote(int samples, TimeSpan window)
    {
        if (samples == 0)
        {
            return Localize("Server_NoData", "No data yet - samples appear while the launcher is open.");
        }

        var first = _serverHistory?.FirstSampleAt(ServerAddress);
        var covered = first is null ? TimeSpan.Zero : DateTimeOffset.Now - first.Value;

        // Under a quarter of the window covered: say so, otherwise the sparse chart looks
        // like a bug rather than a launcher that was only open for an hour.
        return covered < window / 4
            ? Localize("Server_Collecting", "Collecting data: {0} sample(s) so far.", samples)
            : string.Empty;
    }

    /// <summary>Splits "host" or "host:port" for the ping.</summary>
    public static (string Host, int Port) SplitAddress(string address)
    {
        var trimmed = (address ?? string.Empty).Trim();
        var separator = trimmed.LastIndexOf(':');

        if (separator > 0 &&
            int.TryParse(trimmed[(separator + 1)..], out var port) &&
            port is > 0 and <= 65535)
        {
            return (trimmed[..separator], port);
        }

        return (trimmed, ServerPinger.DefaultPort);
    }

    /// <summary>
    /// Points the launcher at the server the selected build pins, falling back to the
    /// launcher default. The catalog can therefore move the server without a release.
    /// </summary>
    private void ApplyServerFromInstance()
    {
        var name = string.IsNullOrWhiteSpace(SelectedInstance?.ServerName)
            ? ServerDefaults.Name
            : SelectedInstance!.ServerName!;

        var address = string.IsNullOrWhiteSpace(SelectedInstance?.ServerAddress)
            ? ServerDefaults.Address
            : SelectedInstance!.ServerAddress!;

        var addressChanged = !string.Equals(address, ServerAddress, StringComparison.OrdinalIgnoreCase);

        ServerName = name;
        ServerAddress = address;

        if (!addressChanged)
        {
            return;
        }

        _statusRetry?.Dispose();
        _statusRetry = null;
        _retrySeconds = 30;
        _statusRequest?.Cancel();
        _statusRequest = null;
        IsServerStatusBusy = false;
        ServerResponded = null;
        RefreshRecentCount();
        ServerOnlineValue = "—";
        ServerPlayers = ServerVersion = ServerMotd = ServerOnlineCaption = string.Empty;
        ServerIcon = null;
        OnPropertyChanged(nameof(ServerJoinHint));
        if (_serverTimer is null) return;
        RefreshServerHistory();
        _ = RefreshServerStatusAsync();
    }

    private static Bitmap? CreateBitmap(byte[] bytes)
    {
        try
        {
            using var stream = new System.IO.MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
