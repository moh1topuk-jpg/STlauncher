using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STlauncher.App.Services;
using STlauncher.Core.Backups;
using STlauncher.Core.Content;
using STlauncher.Core.Instances;
using STlauncher.Core.Java;
using STlauncher.Core.Launch;
using STlauncher.Core.Mods;

namespace STlauncher.App.ViewModels;

/// <summary>
/// Settings, nickname presets, builds and backups. Split out of the main file to keep
/// both readable.
/// </summary>
public partial class MainWindowViewModel
{
    private ContentCatalog? _loadedCatalog;

    // ===================== Window lifecycle =====================

    /// <summary>Raised when the launcher should hide itself after the game starts.</summary>
    public event Action? RequestHideLauncher;

    /// <summary>Raised when the launcher should quit: the game it hid for has closed normally.</summary>
    public event Action? RequestCloseLauncher;

    /// <summary>Raised when the window should disappear entirely while the game runs.</summary>
    public event Action? RequestConcealLauncher;

    /// <summary>Raised when the window should come back: the game ended, or crashed.</summary>
    public event Action? RequestShowLauncher;

    /// <summary>The tray icon was clicked: bring the window back.</summary>
    public void ShowFromTray() => RequestShowLauncher?.Invoke();

    /// <summary>Why the last game ended badly; empty when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGameCrashed))]
    private string _gameCrashNotice = string.Empty;

    public bool HasGameCrashed => !string.IsNullOrEmpty(GameCrashNotice);

    /// <summary>Log of the last run, for the "open log" button next to a crash notice.</summary>
    public string? LastGameLogPath { get; private set; }

    [RelayCommand]
    private void OpenLastGameLog()
    {
        if (string.IsNullOrWhiteSpace(LastGameLogPath) || !System.IO.File.Exists(LastGameLogPath))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = LastGameLogPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Status = Localize("Error_OpenFolder", "Failed to open the folder: {0}", ex.Message);
        }
    }

    // ===================== Launch behaviour =====================

    public ObservableCollection<AfterLaunchOption> AfterLaunchOptions { get; } = new();

    [ObservableProperty]
    private AfterLaunchOption? _selectedAfterLaunchOption;

    [ObservableProperty]
    private AfterLaunchAction _afterLaunch = AfterLaunchAction.Close;

    [ObservableProperty]
    private bool _forceUpdate;

    partial void OnAfterLaunchChanged(AfterLaunchAction value) => PersistSettings();

    partial void OnForceUpdateChanged(bool value) => PersistSettings();

    partial void OnSelectedAfterLaunchOptionChanged(AfterLaunchOption? value)
    {
        if (value is not null)
        {
            AfterLaunch = value.Action;
        }
    }

    /// <summary>Rebuilt when the language changes so the labels stay translated.</summary>
    private void LoadAfterLaunchOptions()
    {
        var current = SelectedAfterLaunchOption?.Action ?? AfterLaunch;

        AfterLaunchOptions.Clear();
        AfterLaunchOptions.Add(new AfterLaunchOption(AfterLaunchAction.Keep,
            Localize("AfterLaunch_Keep", "Keep the launcher open")));
        AfterLaunchOptions.Add(new AfterLaunchOption(AfterLaunchAction.Hide,
            Localize("AfterLaunch_Hide", "Minimize to tray")));
        AfterLaunchOptions.Add(new AfterLaunchOption(AfterLaunchAction.Close,
            Localize("AfterLaunch_Close", "Close the launcher")));

        SelectedAfterLaunchOption = AfterLaunchOptions.FirstOrDefault(o => o.Action == current)
                                    ?? AfterLaunchOptions[^1];
    }

    // ===================== Interface language =====================

    public ObservableCollection<LanguageOption> LanguageOptions { get; } = new();

    [ObservableProperty]
    private LanguageOption? _selectedLanguageOption;

    partial void OnSelectedLanguageOptionChanged(LanguageOption? value)
    {
        if (value is not null)
        {
            Language = value.Code;
        }
    }

    /// <summary>
    /// Languages are listed under their own names. The picker used to show the raw codes
    /// ("ru", "en"), which is the sort of thing only the person who wrote it can read.
    /// </summary>
    private void LoadLanguageOptions()
    {
        LanguageOptions.Clear();

        foreach (var code in _localization.AvailableLanguages)
        {
            LanguageOptions.Add(new LanguageOption(code, NativeLanguageName(code)));
        }

        SelectedLanguageOption = LanguageOptions.FirstOrDefault(o =>
                                     string.Equals(o.Code, Language, StringComparison.OrdinalIgnoreCase))
                                 ?? LanguageOptions.FirstOrDefault();
    }

    private static string NativeLanguageName(string code) => code.ToLowerInvariant() switch
    {
        "ru" => "Русский",
        "en" => "English",
        _ => code
    };

    [ObservableProperty]
    private string _extraGameArgs = string.Empty;

    /// <summary>Window width for the game. Zero means "use the game default".</summary>
    [ObservableProperty]
    private decimal _width;

    [ObservableProperty]
    private decimal _height;

    partial void OnExtraGameArgsChanged(string value) => SyncInstance();

    partial void OnWidthChanged(decimal value)
    {
        SyncInstance();
        OnPropertyChanged(nameof(UseDefaultResolution));
    }

    partial void OnHeightChanged(decimal value)
    {
        SyncInstance();
        OnPropertyChanged(nameof(UseDefaultResolution));
    }

    /// <summary>
    /// "Let the game decide" as a tick box, instead of the 0 × 0 that meant it before and
    /// read as a broken setting.
    /// </summary>
    public bool UseDefaultResolution
    {
        get => Width <= 0 && Height <= 0;
        set
        {
            if (value)
            {
                Width = 0;
                Height = 0;
            }
            else if (Width <= 0 || Height <= 0)
            {
                Width = 1280;
                Height = 720;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>The embers behind the main screen. Off for anyone who finds motion distracting.</summary>
    [ObservableProperty]
    private bool _animatedBackground = true;

    partial void OnAnimatedBackgroundChanged(bool value) => PersistSettings();

    // ===================== Usage statistics =====================

    /// <summary>One anonymous ping per launch. Off means not a single request.</summary>
    [ObservableProperty]
    private bool _usageStats = true;

    private string _installId = string.Empty;

    partial void OnUsageStatsChanged(bool value) => PersistSettings();

    /// <summary>
    /// Sent once, after the first update check, so the ping can say how that went. The
    /// owner cannot get a log from every player behind a block; this is the log.
    /// </summary>
    private void ReportUsage(string updateOutcome)
    {
        if (!UsageStats || !_stats.IsConfigured)
        {
            return;
        }

        _ = _usage.ReportAsync(_stats.StatsUrl, _installId, _updates.CurrentVersion ?? "dev", Language, updateOutcome);
    }

    /// <summary>"ok:mirror" / "fail:GitHub=Blocked;mirror=Timeout", short enough for a blob.</summary>
    private string DescribeUpdateOutcome(Services.UpdateStatus? status)
    {
        static string Label(string source)
            => source == Services.UpdateService.GithubLabel ? "github"
                : source.Contains("workers.dev", StringComparison.OrdinalIgnoreCase) ? "mirror"
                : new Uri(source, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(source).Host : source;

        if (status is { IsSupported: false })
        {
            return "unsupported";
        }

        var failed = string.Join(";", _updates.LastFailures.Select(f => $"{Label(f.Source)}={f.Failure.Kind}"));

        if (status is not null)
        {
            var via = status.Source is { Length: > 0 } source ? Label(source) : "?";
            return failed.Length == 0 ? $"ok:{via}" : $"ok:{via}|{failed}";
        }

        return failed.Length == 0 ? "fail:?" : $"fail:{failed}";
    }

    // ===================== Discord =====================

    /// <summary>"Playing Showtime" under the player's name in Discord.</summary>
    [ObservableProperty]
    private bool _discordPresence = true;

    partial void OnDiscordPresenceChanged(bool value)
    {
        PersistSettings();
        ConfigureDiscord();
    }

    /// <summary>The app id lives in the catalog; without one there is nothing to show.</summary>
    private void ConfigureDiscord()
    {
        _discord.Configure(_loadedCatalog?.DiscordAppId, DiscordPresence);
        ApplyDiscordPresence(playing: IsGameRunning, joinServer: false);
    }

    private void ApplyDiscordPresence(bool playing, bool joinServer)
    {
        var image = _loadedCatalog?.DiscordImageUrl;

        if (playing)
        {
            // Where the game says the player is, not where it was sent at start: until it
            // prints a place, the status names the build and nothing else.
            var place = _location?.Place ?? Core.Launch.GamePlace.Menu;

            _discord.SetPlaying(
                SelectedInstance?.Name ?? string.Empty,
                SelectedInstance?.VersionId,
                SelectedInstance?.Loader.ToString() ?? "Vanilla",
                ServerName,
                ServerDefaults.Website,
                image,
                place,
                place.Kind == Core.Launch.GamePlaceKind.Server && IsPublicServer(place.Address));
        }
        else
        {
            _discord.SetIdle(ServerName, ServerDefaults.Website, image);
        }
    }

    // ===================== Memory =====================

    /// <summary>Physical memory of this machine, so the slider ends where the RAM does.</summary>
    public int TotalMemoryMb { get; } = DetectTotalMemoryMb();

    /// <summary>Upper end of the memory slider: the RAM minus what Windows and the launcher need.</summary>
    public int MemorySliderMax => Math.Max(2048, TotalMemoryMb - 2048);

    /// <summary>Mods switched on in the selected build: what its memory is advised for.</summary>
    private int EnabledModCount => InstalledMods.Count(m => m.IsMod && m.Enabled);

    /// <summary>A shader pack is picked and the build has the mod that loads it.</summary>
    private bool ShadersInUse => HasShaderLoader && !NoShaderActive;

    /// <summary>
    /// What the selected build takes on this machine. Advice only: it is shown beside the
    /// slider and offered, and the number the player has set stays until they change it.
    /// </summary>
    private MemoryRecommendation MemoryRecommendation
        => MemoryAdvice.Recommend(TotalMemoryMb, null, EnabledModCount, ShadersInUse);

    public int RecommendedMemoryMb => Math.Min(MemoryRecommendation.Mb, MemorySliderMax);

    /// <summary>The heap for a build that is being made now, before the player has set anything.</summary>
    private int MemoryForNewBuild(int mods)
        => Math.Min(MemoryAdvice.Recommend(TotalMemoryMb, null, mods, shaders: false).Mb, MemorySliderMax);

    public string MemoryHint => Localize(
        "Settings_MemoryHint",
        "{0} MB of {1} MB - recommended {2} MB {3}",
        (int)MaxMemoryMb,
        TotalMemoryMb,
        RecommendedMemoryMb,
        MemoryReason);

    /// <summary>Why this number: "for 120 mods", and that the machine has no more to give when it holds it back.</summary>
    private string MemoryReason
    {
        get
        {
            var mods = EnabledModCount;

            var what = mods == 0
                ? Localize("Memory_ForNoMods", "for the game without mods")
                : Localize(
                    mods % 10 == 1 && mods % 100 != 11 ? "Memory_ForModsOne" : "Memory_ForModsMany",
                    "for {0} mods",
                    mods);

            if (ShadersInUse)
            {
                what = Localize("Memory_WithShaders", "{0} and shaders", what);
            }

            return MemoryRecommendation.LimitedBy == MemoryLimit.Machine
                ? Localize("Memory_MachineLimit", "{0}; the build would take {1} MB, but this computer needs the rest", what, MemoryRecommendation.WantedMb)
                : what;
        }
    }

    public string RecommendedMemoryLabel => Localize("Settings_MemoryRecommendedValue", "Recommended · {0} MB", RecommendedMemoryMb);

    /// <summary>The mods or the shader of the selected build changed: the advice is for another build now.</summary>
    private void RaiseMemoryAdvice()
    {
        OnPropertyChanged(nameof(RecommendedMemoryMb));
        OnPropertyChanged(nameof(RecommendedMemoryLabel));
        OnPropertyChanged(nameof(MemoryHint));
    }

    [RelayCommand]
    private void UseRecommendedMemory() => MaxMemoryMb = RecommendedMemoryMb;

    /// <summary>Memory no program holds right now, or null when the system does not say.</summary>
    private static int? DetectFreeMemoryMb()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            var free = info.TotalAvailableMemoryBytes - info.MemoryLoadBytes;

            return info.MemoryLoadBytes > 0 && free > 0 ? (int)(free / 1024 / 1024) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static int DetectTotalMemoryMb()
    {
        try
        {
            var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return bytes > 0 ? (int)(bytes / 1024 / 1024) : 8192;
        }
        catch (Exception)
        {
            return 8192;
        }
    }

    // ===================== Nickname editing =====================

    /// <summary>
    /// The name is shown as text and only becomes a field on request: the main screen
    /// is for starting the game, not for filling in forms.
    /// </summary>
    [ObservableProperty]
    private bool _isEditingNickname;

    [RelayCommand]
    private void EditNickname() => IsEditingNickname = true;

    [RelayCommand]
    private void FinishEditingNickname()
    {
        Username = Username.Trim();
        if (!Core.Auth.OfflineAuth.IsValidUsername(Username))
        {
            Status = Localize("Status_InvalidNickname", "Nickname: 3-16 characters, letters, digits and underscore");
            return;
        }
        IsEditingNickname = false;
        PersistSettings();
    }

    /// <summary>Splits a raw argument string, ignoring extra whitespace.</summary>
    public static IReadOnlyList<string> SplitArguments(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Runs the game and reacts once it is up. The process is never killed here, so the
    /// game keeps running even when the launcher closes itself.
    /// </summary>
    private async Task<LaunchResult> LaunchAndReactAsync(LaunchCommand command, LaunchSettings settings)
    {
        void OnStarted()
        {
            Dispatcher.UIThread.Post(() =>
            {
                switch (AfterLaunch)
                {
                    case AfterLaunchAction.Hide:
                        AppendConsole("[launcher] game started - hiding.");
                        RequestHideLauncher?.Invoke();
                        break;

                    case AfterLaunchAction.Close:
                        // Out of sight rather than gone. Exiting here broke the game's
                        // output pipe, cut the log short, and left nobody to report a crash:
                        // to the player the launcher just vanished. It quits for real once
                        // the game has closed normally.
                        AppendConsole("[launcher] game started - hiding until it exits.");
                        RequestConcealLauncher?.Invoke();
                        break;

                    default:
                        AppendConsole("[launcher] game started.");

                        // The window stays; what it does not show is still let go of.
                        _images.Clear();
                        break;
                }
            });
        }

        _gameLauncher.GameStarted += OnStarted;

        LaunchResult result;
        _gameLaunchedAtUtc = DateTime.UtcNow;

        // A Java picked in the settings is the player's: the launcher reports that it is
        // broken and never installs over it.
        var javaPicked = !string.IsNullOrWhiteSpace(settings.JavaPath);

        try
        {
            result = await _launch.RunAsync(
                command,
                settings.GameDirectory,
                javaPicked,
                line => AppendConsole("[launcher] " + PathMask.Mask(line)));
        }
        finally
        {
            _gameLauncher.GameStarted -= OnStarted;
        }

        LastGameLogPath = _gameLauncher.LogFilePath;
        var closedNormally = result.ExitCode == 0 && !result.IsFailedLaunch;

        // Exit code 0 is a normal quit. Anything else is a crash the player must hear
        // about - which is only possible because "close" no longer really closes.
        if (closedNormally)
        {
            GameCrashNotice = string.Empty;
            ClearCrashDiagnosis();
        }
        else
        {
            AnalyzeCrash(result, settings.GameDirectory, command.FileName, javaPicked);

            // A game that never got going is told apart from one that crashed: "closed
            // with an error" sends the player to look for what they did in the game.
            GameCrashNotice = result.StartError != JavaStartError.None
                ? Localize("Game_LaunchFailedNoCode", "Minecraft did not start: Java could not be run.")
                : result.IsFailedLaunch
                    ? Localize("Game_LaunchFailedNotice", "Minecraft did not start (code {0}). The log says why.", NtStatus.Format(result.ExitCode))
                    : Localize(
                        "Game_CrashNotice",
                        "Minecraft closed with an error (code {0}). The game log says why.",
                        NtStatus.Format(result.ExitCode));
        }

        if (AfterLaunch == AfterLaunchAction.Close && closedNormally)
        {
            RequestCloseLauncher?.Invoke();
        }
        else if (AfterLaunch != AfterLaunchAction.Keep)
        {
            RequestShowLauncher?.Invoke();
        }

        return result;
    }

    // ===================== Nickname presets =====================

    public ObservableCollection<string> Nicknames { get; } = new();

    [ObservableProperty]
    private string _newNickname = string.Empty;

    [RelayCommand]
    private void ApplyNickname(string? nickname)
    {
        if (!string.IsNullOrWhiteSpace(nickname))
        {
            Username = nickname;
        }
    }

    [RelayCommand]
    private void SaveNickname()
    {
        var nickname = (NewNickname ?? string.Empty).Trim();

        if (nickname.Length == 0)
        {
            nickname = Username.Trim();
        }

        if (nickname.Length == 0)
        {
            return;
        }

        if (!Core.Auth.OfflineAuth.IsValidUsername(nickname))
        {
            Status = Localize("Status_InvalidNickname", "Nickname: 3-16 characters, letters, digits and underscore");
            return;
        }

        if (!Nicknames.Contains(nickname, StringComparer.OrdinalIgnoreCase))
        {
            Nicknames.Add(nickname);
        }

        Username = nickname;
        NewNickname = string.Empty;
        PersistSettings();
    }

    /// <summary>
    /// Offers another generated name. The generated default is a suggestion, not a
    /// verdict - and rerolling is quicker than inventing one on the spot.
    /// </summary>
    [RelayCommand]
    private void RerollNickname()
    {
        Username = Core.Auth.NicknameGenerator.NextUnused(Nicknames.Append(Username));
        PersistSettings();
    }

    [RelayCommand]
    private void RemoveNickname(string? nickname)
    {
        if (!string.IsNullOrWhiteSpace(nickname))
        {
            Nicknames.Remove(nickname);
            PersistSettings();
        }
    }

    // ===================== Version filters =====================

    [ObservableProperty]
    private bool _showOldReleases;

    [ObservableProperty]
    private bool _showBeta;

    [ObservableProperty]
    private bool _showAlpha;

    partial void OnShowOldReleasesChanged(bool value) => ApplyVersionFilter();

    partial void OnShowBetaChanged(bool value) => ApplyVersionFilter();

    partial void OnShowAlphaChanged(bool value) => ApplyVersionFilter();

    /// <summary>True for releases before 1.5.2, which the launcher hides by default.</summary>
    public static bool IsOldRelease(string versionId)
    {
        var parts = versionId.Split('.');

        if (parts.Length < 2 ||
            !int.TryParse(parts[0], out var major) ||
            !int.TryParse(parts[1], out var minor))
        {
            return true;
        }

        if (major != 1)
        {
            return major < 1;
        }

        if (minor != 5)
        {
            return minor < 5;
        }

        var patch = parts.Length > 2 && int.TryParse(parts[2], out var value) ? value : 0;
        return patch < 2;
    }

    // ===================== Java =====================

    public ObservableCollection<JavaChoice> JavaChoices { get; } = new();

    [ObservableProperty]
    private JavaChoice? _selectedJavaChoice;

    partial void OnSelectedJavaChoiceChanged(JavaChoice? value) => PersistSettings();

    /// <summary>
    /// "Automatic" is there at once; the installed JDKs arrive from a background scan,
    /// because finding them means starting each one, and that used to hold the main
    /// screen for a second on every launch.
    /// </summary>
    private async Task LoadJavaChoicesAsync()
    {
        var auto = Localize("Settings_JavaAuto", "Automatic");

        JavaChoices.Clear();
        JavaChoices.Add(new JavaChoice(auto, null));

        // The remembered path keeps its place even before the scan confirms it.
        if (!string.IsNullOrWhiteSpace(_globalJavaPath))
        {
            JavaChoices.Add(new JavaChoice(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(_globalJavaPath)) ?? _globalJavaPath), _globalJavaPath));
        }

        SelectedJavaChoice = JavaChoices.FirstOrDefault(c =>
                                string.Equals(c.Path, _globalJavaPath, StringComparison.OrdinalIgnoreCase))
                            ?? JavaChoices[0];

        IReadOnlyList<STlauncher.Core.Java.JavaInstallation> found;

        try
        {
            found = await Task.Run(() => _java.DiscoverInstalled());
        }
        catch (Exception ex)
        {
            AppendConsole($"[java] discovery failed: {ex.Message}");
            return;
        }

        var keep = SelectedJavaChoice?.Path;

        for (var i = JavaChoices.Count - 1; i >= 1; i--)
        {
            JavaChoices.RemoveAt(i);
        }

        foreach (var installation in found)
        {
            var display = string.IsNullOrWhiteSpace(installation.Vendor)
                ? $"Java {installation.MajorVersion}"
                : $"Java {installation.MajorVersion} · {installation.Vendor}";

            JavaChoices.Add(new JavaChoice(display, installation.ExecutablePath));
        }

        if (keep is not null && JavaChoices.All(c => !string.Equals(c.Path, keep, StringComparison.OrdinalIgnoreCase)))
        {
            // The remembered Java is gone from the disk; keep the choice visible rather than silently reset it.
            JavaChoices.Add(new JavaChoice(System.IO.Path.GetFileName(keep), keep));
        }

        SelectedJavaChoice = JavaChoices.FirstOrDefault(c =>
                                string.Equals(c.Path, keep, StringComparison.OrdinalIgnoreCase))
                            ?? JavaChoices[0];
    }

    // ===================== Backups =====================

    [ObservableProperty]
    private bool _backupsEnabled;

    [ObservableProperty]
    private bool _backupsBeforeLaunch;

    [ObservableProperty]
    private bool _backupsDaily = true;

    [ObservableProperty]
    private bool _backupsBeforeModChanges = true;

    [ObservableProperty]
    private decimal _backupsMaxCount = 10;

    [ObservableProperty]
    private decimal _backupsMaxTotalMb = 2048;

    [ObservableProperty]
    private string _backupStatus = string.Empty;

    partial void OnBackupsEnabledChanged(bool value) => PersistSettings();

    partial void OnBackupsBeforeLaunchChanged(bool value) => PersistSettings();

    partial void OnBackupsDailyChanged(bool value) => PersistSettings();

    partial void OnBackupsBeforeModChangesChanged(bool value) => PersistSettings();

    partial void OnBackupsMaxCountChanged(decimal value) => PersistSettings();

    partial void OnBackupsMaxTotalMbChanged(decimal value) => PersistSettings();

    public string BackupsDirectory => _backupDirectoryOverride is { Length: > 0 }
        ? _backupDirectoryOverride
        : System.IO.Path.Combine(_paths.Root, "backups");

    private string _backupDirectoryOverride = string.Empty;

    [RelayCommand]
    private Task CreateBackupNowAsync() => CreateBackupAsync(SelectedInstance);

    private bool IsBackupWriting { get; set; }

    private async Task CreateBackupAsync(Instance? instance, bool required = false)
    {
        if (IsMovingData || IsRestoringBackup || IsBackupWriting)
        {
            if (required) throw new InvalidOperationException("Backup unavailable during another file operation.");
            return;
        }
        try
        {
            IsBackupWriting = true;
            if (instance is null)
            {
                return;
            }

            BackupStatus = Localize("Backup_InProgress", "Creating a backup…");
            AppendConsole($"[backup] creating a backup of {instance.Name}");

            var backup = await _backups.CreateAsync(_instances.GameDirectory(instance), BackupsDirectory, instance.Id, instance);
            PruneBackups();
            RefreshBackups();

            BackupStatus = Localize("Backup_Created", "Backup created: {0} ({1} KB)", backup.FileName, backup.Size / 1024);
            AppendConsole($"[backup] {backup.Path}");
        }
        catch (Exception ex)
        {
            BackupStatus = Localize("Backup_Failed", "Backup failed: {0}", ex.Message);
            AppendConsole($"[backup] failed: {ex}");
            if (required) throw new System.IO.IOException(BackupStatus, ex);
        }
        finally
        {
            IsBackupWriting = false;
        }
    }

    [RelayCommand]
    private void OpenBackupsFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(BackupsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = BackupsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            BackupStatus = Localize("Backup_FailedFolder", "Failed to open the backups folder: {0}", ex.Message);
        }
    }

    private void PruneBackups()
        => _backups.Prune(
            BackupsDirectory,
            (int)BackupsMaxCount,
            (long)BackupsMaxTotalMb * 1024 * 1024);

    /// <summary>
    /// Creates a backup when the configured trigger applies. There is no background
    /// timer: the "once a day" rule is evaluated when the launcher actually launches
    /// the game or touches mods.
    /// </summary>
    public Task<bool> MaybeBackupAsync(BackupTrigger trigger) => MaybeBackupAsync(trigger, SelectedInstance);

    /// <summary>
    /// The same, for a named build: an install backs up the build it was started for,
    /// which may no longer be the one open by the time it gets to it.
    /// </summary>
    public async Task<bool> MaybeBackupAsync(BackupTrigger trigger, Instance? instance)
    {
        if (!BackupsEnabled || instance is null)
        {
            return false;
        }

        var due = trigger switch
        {
            BackupTrigger.BeforeLaunch => BackupsBeforeLaunch || (BackupsDaily && IsDailyBackupDue(instance)),
            BackupTrigger.BeforeModChange => BackupsBeforeModChanges,
            _ => false
        };

        if (!due)
        {
            return false;
        }

        await CreateBackupAsync(instance, required: true);
        return true;
    }

    private bool IsDailyBackupDue(Instance instance)
    {
        var latest = _backups.List(BackupsDirectory, instance.Id).FirstOrDefault();

        return latest is null || DateTimeOffset.Now - latest.CreatedAt >= TimeSpan.FromDays(1);
    }

    /// <summary>
    /// Looks up a localized string. The fallback keeps the UI readable if a key is
    /// missing, and the UI resource tests fail the build in that case anyway.
    /// </summary>
    public static string Localize(string key, string fallback, params object?[] args)
    {
        var text = Application.Current?.Resources.TryGetResource(key, null, out var value) == true &&
                   value is string found
            ? found
            : fallback;

        return args.Length == 0 ? text : string.Format(text, args);
    }
}

public sealed record JavaChoice(string Display, string? Path);

/// <summary>An interface language, shown under its own name rather than as a code.</summary>
public sealed record LanguageOption(string Code, string Display);

public sealed record AfterLaunchOption(AfterLaunchAction Action, string Display);

/// <summary>What caused a backup check.</summary>
public enum BackupTrigger
{
    BeforeLaunch,
    BeforeModChange
}
