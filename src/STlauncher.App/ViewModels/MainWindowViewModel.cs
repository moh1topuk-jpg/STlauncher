using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STlauncher.App.Services;
using STlauncher.Core;
using STlauncher.Core.Auth;
using STlauncher.Core.Backups;
using STlauncher.Core.Content;
using STlauncher.Core.Http;
using STlauncher.Core.Instances;
using STlauncher.Core.Java;
using STlauncher.Core.Launch;
using STlauncher.Core.Loaders;
using STlauncher.Core.Metadata;
using STlauncher.Core.Mods;
using STlauncher.Core.Modpacks;
using STlauncher.Core.Server;
using STlauncher.Core.Versions;

namespace STlauncher.App.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly VersionService _versions;
    private readonly LaunchService _launch;
    private readonly LoaderService _loaders;
    private readonly SettingsService _settings;
    private readonly SkinService _skins;
    private readonly RemoteImageService _images;
    private readonly TranslationService _translations;
    private readonly ModrinthClient _modrinth;
    private readonly CurseForgeClient _curseForge;
    private readonly ModManager _mods;
    private readonly ModpackInstaller _modpacks;
    private readonly ContentCatalogService _catalog;
    private readonly STlauncher.Core.Server.ServerStatsClient _stats;
    private readonly CatalogInstaller _catalogInstaller;
    private readonly VerifiedFileCache _verifiedFiles;
    private readonly SupportReportSender _reportSender;
    private readonly UpdateService _updates;
    private readonly STlauncher.Core.Diagnostics.NetworkDiagnostics _network;
    private readonly InstanceManager _instances;
    private readonly LocalizationService _localization;
    private readonly ThemeService _themes;
    private readonly JavaManager _java;
    private readonly InstanceBackupService _backups;
    private readonly STlauncher.Core.Import.InstanceImporter _importer;
    private readonly LauncherPaths _paths;
    private readonly GameLauncher _gameLauncher;
    private readonly DiscordPresenceService _discord;
    private readonly UsageReporter _usage;
    private readonly DownloadClient _downloader;
    private readonly DreamDisplaysFiles _dreamDisplays;
    private readonly PreparedFiles _prepared;

    private List<VersionSummary> _allVersions = new();
    private bool _initialized;
    private bool _applyingInstance;
    private string _globalJavaPath = string.Empty;
    private CancellationTokenSource? _avatarCts;
    private CancellationTokenSource? _loaderVersionsCts;
    private Task? _loaderFetch;
    private (Instance? Build, LoaderKind Kind, string? Version) _loaderKey;

    /// <summary>Catalog builds the player deleted, so the sync stops recreating them.</summary>
    private readonly HashSet<string> _dismissedBuildIds = new(StringComparer.OrdinalIgnoreCase);


    public MainWindowViewModel(
        VersionService versions,
        LaunchService launch,
        LoaderService loaders,
        SettingsService settings,
        SkinService skins,
        RemoteImageService images,
        TranslationService translations,
        ModrinthClient modrinth,
        CurseForgeClient curseForge,
        ModManager mods,
        ModpackInstaller modpacks,
        ContentCatalogService catalog,
        STlauncher.Core.Server.ServerStatsClient stats,
        CatalogInstaller catalogInstaller,
        VerifiedFileCache verifiedFiles,
        SupportReportSender reportSender,
        UpdateService updates,
        InstanceManager instances,
        LocalizationService localization,
        ThemeService theme,
        JavaManager java,
        InstanceBackupService backups,
        STlauncher.Core.Import.InstanceImporter importer,
        LauncherPaths paths,
        GameLauncher gameLauncher,
        DiscordPresenceService discord,
        UsageReporter usage,
        STlauncher.Core.Diagnostics.NetworkDiagnostics network,
        HostingServices hosting,
        DownloadClient downloader,
        PreparedFiles prepared,
        DreamDisplaysFiles dreamDisplays)
    {
        _dreamDisplays = dreamDisplays;
        _network = network;
        _downloader = downloader;
        _prepared = prepared;
        _versions = versions;
        _launch = launch;
        _loaders = loaders;
        _settings = settings;
        _skins = skins;
        _images = images;
        _translations = translations;
        _modrinth = modrinth;
        _curseForge = curseForge;
        _mods = mods;
        _modpacks = modpacks;
        _catalog = catalog;
        _stats = stats;
        _statusProbe = new STlauncher.Core.Server.ServerStatusProbe(log: AppendConsole);
        _catalogInstaller = catalogInstaller;
        _verifiedFiles = verifiedFiles;
        _reportSender = reportSender;
        _updates = updates;
        _instances = instances;
        _localization = localization;
        _themes = theme;
        _java = java;
        _backups = backups;
        _importer = importer;
        _paths = paths;
        _gameLauncher = gameLauncher;
        _discord = discord;
        _usage = usage;

        // Settings are written a moment after they are asked for, off this thread; a write
        // that fails there is told the same way a failed save always was.
        _settings.SaveFailed += ex => Dispatcher.UIThread.Post(
            () => Status = Localize("Error_SaveSettings", "Could not save settings: {0}", ex.Message));

        // My server: see MainWindowViewModel.Host.cs.
        AttachHosting(hosting);

        // The skin in the game: see MainWindowViewModel.SkinInGame.cs.
        AttachSkinInGame();

        // Streamer mode: see MainWindowViewModel.StreamerMode.cs.
        AttachStreamerMode();
    }

    public ObservableCollection<Instance> Instances { get; } = new();

    public ObservableCollection<VersionSummary> Versions { get; } = new();

    public ObservableCollection<LoaderVersion> LoaderVersions { get; } = new();

    public IReadOnlyList<LoaderKind> LoaderKinds { get; } = Enum.GetValues<LoaderKind>();

    [ObservableProperty]
    private VersionSummary? _selectedVersion;

    [ObservableProperty]
    private LoaderKind _selectedLoader = LoaderKind.Vanilla;

    [ObservableProperty]
    private LoaderVersion? _selectedLoaderVersion;

    [ObservableProperty]
    private bool _isLoaderBusy;

    /// <summary>The player's skin texture; the face and the 3D model are both drawn from it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SkinSourceLabel))]
    private Services.PlayerSkin? _playerSkin;

    /// <summary>
    /// Where the skin came from, under the model. A player whose skin does not show
    /// deserves to know why: the name is not at Mojang, TLauncher or ely.by.
    /// </summary>
    public string SkinSourceLabel => PlayerSkin switch
    {
        null => string.Empty,

        // Skins: a skin from the player's own library, or the reminder that none is worn yet.
        { Source: Services.SkinService.LibrarySource } => Localize("Skins_FromLibrary", "Skin from your library: {0}", WornSkinName),
        { IsDefault: true } when SelectedSkinSource == Services.SkinSource.Library
            => Localize("Skins_LibraryNoneWorn", "No library skin is worn yet. Open Skins and press Wear on one."),

        { IsDefault: true } when SelectedSkinSource != Services.SkinSource.Auto
            => Localize("Skin_NoneAt", "{0} has no skin for this name", SkinSourceName(SelectedSkinSource)),
        { IsDefault: true } => Localize("Skin_NotFound", "No skin found for this name at Mojang, TLauncher or ely.by"),
        { Source: "cache" } => Localize("Skin_FromCache", "Skin from the last successful check"),
        { Source: { Length: > 0 } source } => Localize("Skin_From", "Skin from {0}", source),
        _ => string.Empty
    };

    // ===================== Skin system =====================
    // A player may have a skin in several systems - one on TLauncher, another on
    // ely.by. The row under the model lets them look at each and keep the one they mean.

    [ObservableProperty]
    private Services.SkinSource _selectedSkinSource = Services.SkinSource.Auto;

    public bool IsSkinSourceAuto => SelectedSkinSource == Services.SkinSource.Auto;
    public bool IsSkinSourceMojang => SelectedSkinSource == Services.SkinSource.Mojang;
    public bool IsSkinSourceTLauncher => SelectedSkinSource == Services.SkinSource.TLauncher;
    public bool IsSkinSourceElyBy => SelectedSkinSource == Services.SkinSource.ElyBy;

    partial void OnSelectedSkinSourceChanged(Services.SkinSource value)
    {
        RefreshSkinSourceFlags();
        PersistSettings();
        OnPropertyChanged(nameof(SkinSourceLabel));
        if (!_settingsLoading) _ = UpdateAvatarAsync();
    }

    private void RefreshSkinSourceFlags()
    {
        OnPropertyChanged(nameof(IsSkinSourceAuto));
        OnPropertyChanged(nameof(IsSkinSourceMojang));
        OnPropertyChanged(nameof(IsSkinSourceTLauncher));
        OnPropertyChanged(nameof(IsSkinSourceElyBy));

        // Skins: the library as a source, and which card says "worn".
        OnPropertyChanged(nameof(IsSkinSourceLibrary));
        RefreshWornSkinFlags();
    }

    [RelayCommand]
    private void SelectSkinSource(string? source)
    {
        if (Enum.TryParse<Services.SkinSource>(source, ignoreCase: true, out var parsed))
        {
            SelectedSkinSource = parsed;
        }
    }

    private static string SkinSourceName(Services.SkinSource source) => source switch
    {
        Services.SkinSource.Mojang => "Mojang",
        Services.SkinSource.TLauncher => "TLauncher",
        Services.SkinSource.ElyBy => "ely.by",
        _ => "Auto"
    };


    [ObservableProperty]
    private string _username = "Player";

    [ObservableProperty]
    private decimal _maxMemoryMb = 2048;

    [ObservableProperty]
    private decimal _minMemoryMb = 512;

    [ObservableProperty]
    private bool _showSnapshots;

    [ObservableProperty]
    private ShellSection _section = ShellSection.Game;

    [ObservableProperty]
    private string _language = LocalizationService.DefaultLanguage;

    [ObservableProperty]
    private bool _showDeveloperConsole;

    /// <summary>Server-owner fields in the developer section. Set in settings.json only.</summary>
    [ObservableProperty]
    private bool _showOwnerTools;

    public bool IsGameSection => Section == ShellSection.Game;
    public bool IsBuildsSection => Section == ShellSection.Builds;
    public bool IsModsSection => Section == ShellSection.Mods;
    public bool IsServerSection => Section == ShellSection.Server;
    public bool IsConsoleSection => Section == ShellSection.Console;
    public bool IsSettingsSection => Section == ShellSection.Settings;

    /// <summary>The launch progress block is shown while preparing or running.</summary>
    public bool ShowLaunchProgress => IsBusy || IsGameRunning || IsBuildSyncBusy;

    private DispatcherTimer? _updateTimer;


    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLaunchProgress));
        OnPropertyChanged(nameof(CanRepairBuild));
    }

    partial void OnIsGameRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLaunchProgress));
        OnPropertyChanged(nameof(CanRepairBuild));
        OnPropertyChanged(nameof(CanEditPacks));
        RaiseBoostState();
        OnWorldsGameStateChanged();
    }

    [ObservableProperty]
    private string _status = string.Empty;

    private DispatcherTimer? _statusExpiry;

    /// <summary>
    /// A status line is news, and news goes stale: whatever was said clears itself after
    /// a while, unless something is still running. Before this, the last message of a
    /// session - often "Searching Modrinth…" - sat in the status bar until the launcher
    /// was closed.
    /// </summary>
    partial void OnStatusChanged(string value)
    {
        _statusExpiry?.Stop();

        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        _statusExpiry ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _statusExpiry.Tick -= OnStatusExpired;
        _statusExpiry.Tick += OnStatusExpired;
        _statusExpiry.Start();
    }

    private void OnStatusExpired(object? sender, EventArgs e)
    {
        _statusExpiry?.Stop();

        if (!IsBusy && !IsGameRunning && !IsModsBusy && !IsBrowserBusy && !IsBuildImportBusy)
        {
            Status = string.Empty;
        }
    }

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isGameRunning;

    [ObservableProperty]
    private Instance? _selectedInstance;

    [ObservableProperty]
    private string _newInstanceName = string.Empty;

    [ObservableProperty]
    private string _instanceNameEdit = string.Empty;

    /// <summary>Number of catalog mods the current build installs before launch.</summary>
    public int BuildModCount => SelectedInstance?.ModCount ?? 0;

    /// <summary>
    /// "109 mods" in the build's header, with "20 off" after it when some are switched off.
    /// The same number the mods tab shows, from the same list.
    /// </summary>
    public string BuildModCountLabel
    {
        get
        {
            var text = (string)Converters.ModCountConverter.Instance.Convert(BuildModCount, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture);
            var off = InstalledMods.Count(m => m.IsMod && !m.Enabled);

            return off > 0 && InstalledMods.Count == BuildModCount
                ? text + " · " + Localize("Mods_OffCount", "{0} off", off)
                : text;
        }
    }

    /// <summary>
    /// The selected build starts from its own profile, brought over from another launcher.
    /// Its version and loader are what that profile says; changing them here would do
    /// nothing, so the settings show them read-only.
    /// </summary>
    public bool IsProfileBuild => !string.IsNullOrWhiteSpace(SelectedInstance?.ProfileVersionId);

    public bool IsNotProfileBuild => !IsProfileBuild;

    public string ProfileBuildHint => IsProfileBuild
        ? Localize(
            "Game_ProfileBuild",
            "Started by its own profile \"{0}\": Minecraft {1}, {2} {3}. The version and loader are set by that profile.",
            SelectedInstance!.ProfileVersionId!,
            SelectedInstance.VersionId ?? "?",
            SelectedInstance.Loader,
            SelectedInstance.LoaderVersion ?? string.Empty)
        : string.Empty;

    public string InstanceDirectory
        => SelectedInstance is null
            ? _paths.InstanceDirectory("default")
            : _instances.GameDirectory(SelectedInstance);

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        // Where the start goes: each step's cost lands in the log, so a slow launch can be
        // read off instead of guessed at.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var lastMark = 0L;
        void Trace(string step)
        {
            var now = clock.ElapsedMilliseconds;
            AppendConsole($"[startup] {step}: {now - lastMark} ms (at {now} ms)");
            lastMark = now;
        }

        try
        {
            // The part the lines below cannot see: from the process starting to the window being up.
            var sinceStart = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
            AppendConsole($"[startup] window up {sinceStart.TotalMilliseconds:F0} ms after the process started");
        }
        catch (Exception)
        {
            // A number for the log only.
        }

        // Read before anything below saves: the first save is what ends "first run".
        var isFirstRun = !_settings.Exists;
        var settings = _settings.Load();

        // Nothing is saved while the stored values are being copied in below, and what
        // is asked for during the rest of the start is written once, at its end: see the flags.
        _settingsLoading = true;
        _settingsHeld = true;

        // A shared "Player" default means several people on the server end up with one
        // skin and one offline UUID, so a fresh installation gets a name of its own.
        Username = NicknameGenerator.IsPlaceholder(settings.Username)
            ? NicknameGenerator.NextUnused(settings.Nicknames)
            : settings.Username;

        ShowSnapshots = settings.ShowSnapshots;
        // The change handler configures the service - address and mirror together.
        CatalogUrl = ResolveCatalogUrl(settings.CatalogUrl);
        ServerStatsUrl = settings.ServerStatsUrl ?? string.Empty;
        Language = LocalizationService.Normalize(settings.Language);
        ShowDeveloperConsole = settings.ShowDeveloperConsole;
        ShowOwnerTools = settings.OwnerTools;

        ShowOldReleases = settings.ShowOldReleases;
        ShowBeta = settings.ShowBeta;
        ShowAlpha = settings.ShowAlpha;

        AfterLaunch = settings.AfterLaunch;
        ForceUpdate = settings.ForceUpdate;
        _globalJavaPath = settings.JavaPath ?? string.Empty;
        ShareFiles = settings.ShareFiles;

        BackupsEnabled = settings.BackupsEnabled;
        BackupsBeforeLaunch = settings.BackupsBeforeLaunch;
        BackupsDaily = settings.BackupsDaily;
        BackupsBeforeModChanges = settings.BackupsBeforeModChanges;
        BackupsMaxCount = settings.BackupsMaxCount;
        BackupsMaxTotalMb = settings.BackupsMaxTotalMb;
        _backupDirectoryOverride = settings.BackupsDirectory ?? string.Empty;

        ImportSuggestionDismissed = settings.ImportSuggestionDismissed;
        _buildShareAccepted = settings.BuildShareAccepted;
        _importScanEmptyAt = settings.ImportScanEmptyAt;
        AnimatedBackground = settings.AnimatedBackground;
        ModUpdateOffers = Enum.TryParse<STlauncher.Core.Mods.ModUpdateFrequency>(settings.ModUpdateOffers, true, out var offers)
            ? offers
            : STlauncher.Core.Mods.ModUpdateFrequency.Daily;
        LoadSeason(settings.SeasonalLook, settings.SeasonGreetingClosed);
        AnimationFps = NormalizeAnimationFps(settings.AnimationFps);
        Controls.SkinViewer.FrameCap = AnimationFps;
        UiScale = NormalizeUiScale(settings.UiScale);
        PreferDiscreteGpu = settings.PreferDiscreteGpu;
        ModsSort = Enum.TryParse<ModsSortOrder>(settings.ModsSort, ignoreCase: true, out var modsSort) ? modsSort : ModsSortOrder.Default;
        RestoreFriendsTab(settings.FriendsTab);
        LoadAppearance(settings.Theme, settings.Accent);
        DiscordPresence = settings.DiscordPresence;
        StreamerMode = settings.StreamerMode;
        ReportTelegram = settings.ReportTelegram;
        PrepareAhead = settings.PrepareAhead;
        _safeModeRestore = settings.SafeModeRestore?.ToList() ?? new List<string>();
        UsageStats = settings.UsageStats;
        _installId = string.IsNullOrWhiteSpace(settings.InstallId) ? Guid.NewGuid().ToString("N") : settings.InstallId!;
        LoadBuildChangeNotice(settings.BuildChangeLines, settings.BuildChangeTitle);
        LoadWhatsNew(settings.LastSeenVersion);

        _dismissedBuildIds.Clear();
        foreach (var dismissed in settings.DismissedBuildIds)
        {
            if (!string.IsNullOrWhiteSpace(dismissed))
            {
                _dismissedBuildIds.Add(dismissed);
            }
        }

        Nicknames.Clear();
        foreach (var nickname in settings.Nicknames)
        {
            if (!string.IsNullOrWhiteSpace(nickname))
            {
                Nicknames.Add(nickname);
            }
        }

        if (Enum.TryParse<Services.SkinSource>(settings.SkinSource, ignoreCase: true, out var skinSource))
        {
            // Start a single request after both the source and the username are known.
            SelectedSkinSource = skinSource;
        }

        _settingsLoading = false;
        _ = UpdateAvatarAsync();

        var javaChoices = LoadJavaChoicesAsync();
        LoadAfterLaunchOptions();
        LoadLanguageOptions();
        Trace("settings and lists");
        await YieldToFrame();

        Status = Localize("Status_Ready", "Ready");
        CatalogStatus = Localize("Catalog_NotLoaded", "Catalog not loaded yet");
        UpdateStatus = _updates.IsSupported
            ? Localize("Update_Idle", "Current version: {0}", _updates.CurrentVersion)
            : Localize("Update_OnlyInstalled", "Updates are only available in the installed build");


        _gameLauncher.OutputReceived += line => AppendConsole(line);
        _gameLauncher.ErrorReceived += line => AppendConsole(line);
        StartConsoleFlusher();


        await LoadLocalBuildsAsync(settings.SelectedInstanceId);
        Trace("instances");
        await YieldToFrame();
        StartServerMonitoring(await _localHistory!);
        _localHistory = null;
        if (SelectedInstance is not null)
        {
            IsStartupReady = true;
            Trace("build on screen");
        }

        await YieldToFrame();
        // The catalog has to be read before the first instance is created: a fresh
        // installation should start from the recommended build, not from an empty profile.
        // Fetch independent lists concurrently. Apply them only after the catalog has selected the build.
        // A cache hit reads and parses the entire manifest before the first await.
        var manifestRequest = Task.Run(() => _versions.GetManifestAsync());
        await LoadCatalogAsync();
        Trace("catalog");
        await YieldToFrame();

        // Right after the catalog, which is what points the check at the mirror, and
        // before anything else that could fail and leave the check never started.
        StartUpdateWatcher();

        if (_allInstances.Count == 0 && _instances.HasAnyInstanceDirectory())
        {
            // A build folder is right there but its definition could not be read.
            // Creating a new profile would bury it - and its worlds and mods - forever.
            Status = Localize(
                "Instance_Unreadable",
                "A build could not be read and was left untouched: {0}",
                string.Join(", ", _instances.UnreadableDefinitions.Select(System.IO.Path.GetFileName)));
        }

        // Creates the recommended build on a fresh installation and re-applies whatever
        // changed in the catalog to the build that came from it. Runs on every start, so
        // the launcher is in step with the repository before the player touches anything.
        var recommended = SyncRecommendedBuild(Snapshot(settings));

        ApplyBuildFilter();
        Trace("build sync");
        await YieldToFrame();

        await ApplyManifestAsync(manifestRequest);
        Trace("version list");

        if (SelectedInstance is null && Instances.Count > 0)
        {
            var initial = Instances.FirstOrDefault(i =>
                string.Equals(i.Id, recommended?.Id, StringComparison.OrdinalIgnoreCase)) ?? Instances[0];
            var local = await Task.Run(() => ScanBuild(initial));
            if (Instances.Contains(initial)) ApplyStartupSelection(local);
        }

        await LoadLoaderVersionsAsync();
        Trace("loader versions");

        // A fresh installation has no remembered build; the splash waits for this one.
        IsStartupReady = true;

        if (SelectedInstance?.LoaderVersion is { Length: > 0 } loaderVersion)
        {
            SelectedLoaderVersion = LoaderVersions.FirstOrDefault(v => v.Version == loaderVersion)
                                    ?? SelectedLoaderVersion;
        }

        Trace("loader pick");


        // Selecting the build has listed its mods already; only a start that selected
        // nothing (no builds at all) still has the empty state to put up.
        if (!ReferenceEquals(_modsListedFor, SelectedInstance) || SelectedInstance is null)
        {
            RefreshMods();
        }

        Trace("mods");

        // A safe-mode launch that took the launcher down with the game left the player's
        // mods switched off; put them back before anything else is shown.
        if (_safeModeRestore.Count > 0)
        {
            RestoreSafeMode();
        }

        // The mod catalog is not asked for here any more: categories, a page of twenty
        // mods, their logos and translations are fetched when the catalog is opened.
        MarkBrowserStale();
        await javaChoices;
        Trace("java scan");
        AppendConsole($"[mem] managed {GC.GetTotalMemory(false) / 1024 / 1024} MB, working set {Environment.WorkingSet / 1024 / 1024} MB");

        // A nickname generated a moment ago only becomes this installation's identity
        // once it is on disk; without this it would be regenerated on the next start.
        // It is also the one write for everything the start itself asked to be saved.
        _settingsHeld = false;
        _settingsOwed = false;
        PersistSettings();
        try
        {
            await Task.Run(_settings.Flush);
        }
        catch (Exception ex)
        {
            Status = Localize("Error_SaveSettings", "Could not save settings: {0}", ex.Message);
        }

        // The tour, for a brand-new installation only. It sits over the window while the
        // build syncs and the versions load underneath, so nothing waits for it.
        StartOnboardingIfFirstRun(!isFirstRun);

        // Deliberately not awaited: the window is already usable, and the missing mods
        // download in the background while the player reads the page.
        // Then, if the player turned it on, the next files are prepared in advance.
        _ = StartupSyncThenPrepareAsync(recommended);

        // Also in the background: is there anything to bring over from another launcher?
        _ = LookForImportableBuildsAsync();
    }

    /// <summary>The settings the build sync needs, captured before anything edits them.</summary>
    private AppSettingsSnapshot Snapshot(AppSettings settings)
        => new(
            settings.MaxMemoryMb,
            settings.MinMemoryMb,
            settings.Loader,
            settings.LoaderVersion,
            settings.SelectedVersionId,
            _dismissedBuildIds.ToList());

    /// <summary>
    /// Upgrades installations that still hold the previous default catalog URL, while
    /// leaving a deliberately customised address untouched.
    /// </summary>
    private static string ResolveCatalogUrl(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored) ||
            string.Equals(stored, AppSettings.LegacyCatalogUrl, StringComparison.OrdinalIgnoreCase))
        {
            return AppSettings.DefaultCatalogUrl;
        }

        return stored;
    }

    [RelayCommand]
    private void CreateInstance()
    {
        try
        {
            var name = string.IsNullOrWhiteSpace(NewInstanceName) ? "New instance" : NewInstanceName.Trim();
            var instance = _instances.Create(name);

            _allInstances.Add(instance);
            ApplyBuildFilter();
            SelectedInstance = instance;
            NewInstanceName = string.Empty;
            Status = Localize("Status_BuildCreated", "Build \"{0}\" created", instance.Name);
        }
        catch (Exception ex)
        {
            Status = Localize("Error_CreateBuild", "Failed to create the build: {0}", ex.Message);
        }
    }

    [RelayCommand]
    private void DeleteInstance()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        try
        {
            var name = SelectedInstance.Name;

            // Remember that this catalog build was removed on purpose, otherwise the
            // startup sync would put it straight back on the next launch.
            if (!string.IsNullOrWhiteSpace(SelectedInstance.CatalogBuildId))
            {
                _dismissedBuildIds.Add(SelectedInstance.CatalogBuildId!);
            }

            _instances.Delete(SelectedInstance.Id);
            _modFileCounts.Remove(SelectedInstance.Id);
            _allInstances.RemoveAll(i => i.Id == SelectedInstance.Id);
            ApplyBuildFilter();
            SelectedInstance = Instances.FirstOrDefault();

            // Deleting the last build leaves nothing to select, and the selection handler
            // is what normally saves settings - including the dismissal recorded above.
            PersistSettings();

            Status = Localize("Status_BuildDeleted", "Build \"{0}\" deleted", name);
        }
        catch (Exception ex)
        {
            Status = Localize("Error_DeleteBuild", "Failed to delete the build: {0}", ex.Message);
        }
    }

    [RelayCommand]
    private void DuplicateInstance()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        try
        {
            var sourceName = SelectedInstance.Name;
            // The copy is deliberately not linked to the catalog build: it is the
            // player's own from here on, and the sync must leave it alone.
            var copy = _instances.Duplicate(SelectedInstance.Id);

            _allInstances.Add(copy);
            ApplyBuildFilter();
            SelectedInstance = copy;
            Status = Localize("Status_BuildDuplicated", "Build \"{0}\" created from \"{1}\"", copy.Name, sourceName);
        }
        catch (Exception ex)
        {
            Status = Localize("Error_DuplicateBuild", "Failed to duplicate the build: {0}", ex.Message);
        }
    }

    [RelayCommand]
    private void RenameInstance()
    {
        if (SelectedInstance is null || string.IsNullOrWhiteSpace(InstanceNameEdit))
        {
            return;
        }

        try
        {
            SelectedInstance.Name = InstanceNameEdit.Trim();
            _instances.Save(SelectedInstance);

            // The collection holds the same object, so refresh the list item text.
            RefreshBuildListItem(SelectedInstance);
            Status = Localize("Status_BuildRenamed", "Build renamed to \"{0}\"", SelectedInstance.Name);
        }
        catch (Exception ex)
        {
            Status = Localize("Error_RenameBuild", "Failed to rename the build: {0}", ex.Message);
        }
    }

    [RelayCommand]
    private Task LoadVersionsAsync() => ApplyManifestAsync(_versions.GetManifestAsync());

    private async Task ApplyManifestAsync(Task<VersionManifest> request)
    {
        try
        {
            IsBusy = true;
            Status = Localize("Status_LoadingVersions", "Loading version list…");

            var manifest = await request;
            _allVersions = manifest.Versions;
            ApplyVersionFilter();

            Status = SelectedVersion is not null
                ? Localize("Status_VersionsLoaded", "{0} versions loaded", Versions.Count)
                : Localize("Status_NoVersions", "No versions found");
        }
        catch (Exception ex)
        {
            Status = Localize("Error_LoadVersions", "Failed to load versions: {0}", ex.Message);
            AppendConsole(ex.ToString());
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task PlayAsync() => StartAsync(joinServer: false);

    [RelayCommand]
    private Task PlayOnServerAsync() => StartAsync(joinServer: true);

    private async Task StartAsync(bool joinServer)
    {
        if (_settingsHeld)
        {
            Status = Localize("Status_LoadingVersions", "Loading version list…");
            return;
        }
        if (IsBusy || IsRestoringBackup || IsMovingData || IsBuildImportBusy || IsBackupWriting)
        {
            return;
        }

        // An imported build starts from its own profile and needs no version picked here.
        var profileId = SelectedInstance?.ProfileVersionId;

        // That profile gone from the disk (an older launcher deleted it as "game files to
        // download again"; nothing can fetch it back): the build still says which game and
        // which loader it is, so it starts the way a build of the launcher's own would.
        var profileLost = !string.IsNullOrWhiteSpace(profileId) &&
                          !System.IO.File.Exists(_paths.VersionJsonPath(profileId)) &&
                          SelectedInstance is { Loader: not LoaderKind.Vanilla, VersionId.Length: > 0, LoaderVersion.Length: > 0 }
            ? SelectedInstance
            : null;

        if (profileLost is not null)
        {
            AppendConsole($"[launch] the build's own profile '{profileId}' is missing; starting {profileLost.Loader} {profileLost.LoaderVersion} for {profileLost.VersionId} instead");
            profileId = null;
        }

        var loader = profileLost?.Loader ?? SelectedLoader;

        if (SelectedVersion is null && profileLost is null && string.IsNullOrWhiteSpace(profileId))
        {
            Status = Localize("Status_SelectVersion", "Select a version first");
            return;
        }

        if (!OfflineAuth.IsValidUsername(Username))
        {
            Status = Localize("Status_InvalidNickname", "Nickname: 3-16 characters, letters, digits and underscore");
            return;
        }

        if (await IsBuildGameRunningAsync())
        {
            return;
        }

        try
        {
            IsBusy = true;
            Progress = 0;
            BeginLaunchStages(withLoader: loader != LoaderKind.Vanilla && string.IsNullOrWhiteSpace(profileId));
            var gameVersionId = profileLost?.VersionId ?? SelectedVersion?.Id;
            var launchLoaderVersion = profileLost?.LoaderVersion ?? SelectedLoaderVersion?.Version ?? SelectedInstance?.LoaderVersion;
            AppendConsole($"--- Launching {(string.IsNullOrWhiteSpace(profileId) ? gameVersionId : profileId)} as {Username} ---");
            await MaybeBackupAsync(BackupTrigger.BeforeLaunch);

            var account = OfflineAuth.Login(Username);

            // On disk before the game starts: the launcher may be closed, hidden or
            // killed with the game from here on.
            PersistSettings(now: true);

            var versionId = string.IsNullOrWhiteSpace(profileId) ? gameVersionId! : profileId!;

            // A profile build already carries its loader; installing one over it would
            // launch a different build from the one that was imported.
            if (loader != LoaderKind.Vanilla && string.IsNullOrWhiteSpace(profileId))
            {
                Status = Localize("Status_InstallingLoader", "Installing {0}…", loader);
                Mark(_stageLoader, LaunchStageState.Active);
                AppendConsole($"--- Installing {loader} for {versionId} ---");

                var gameJava = (await _versions.ResolveAsync(versionId)).RequiredJavaMajor;
                var installerLog = new Progress<string>(line => AppendConsole(line));

                versionId = await _loaders.InstallAsync(
                    loader,
                    versionId,
                    launchLoaderVersion,
                    gameJava,
                    installerLog);

                AppendConsole($"--- Loader ready: {versionId} ---");
                Mark(_stageLoader, LaunchStageState.Done, Localize("Launch_Done", "done"));
            }

            // A startup sync may still be downloading into the same mods folder.
            Mark(_stageMods, LaunchStageState.Active);
            await WaitForBuildSyncAsync();

            Status = Localize("Status_CheckingBuildMods", "Checking build mods…");

            // An offer still on the main screen means the player has not said yes: the
            // game starts with the build exactly as it is.
            // A build put back as it was keeps its files until the player takes the
            // catalog's changes again: fetching them here would undo the restore.
            if (SelectedInstance is { } selected)
            {
                if (CatalogBatch.KeepAcceptedVersion(selected, _pendingSyncInstance == selected) || _loadedCatalog is null)
                {
                    var missing = CatalogBatch.MissingRequired(selected, InstanceDirectory).ToList();
                    if (missing.Count > 0)
                        throw new System.IO.IOException(Localize("Builds_MissingRequired", "Required files are missing: {0}", string.Join(", ", missing)));
                }
                else await EnsureBuildItemsInstalledAsync(selected);
                RefreshMods();
            }

            await EnsureDreamDisplaysFilesAsync();

            // A build with "show my skin in the game" on gets the worn skin now.
            PrepareSkinInGame(SelectedInstance);

            var settings = new LaunchSettings
            {
                GameDirectory = InstanceDirectory,
                MaxMemoryMb = (int)MaxMemoryMb,
                MinMemoryMb = (int)MinMemoryMb,
                Width = SelectedInstance?.Width,
                Height = SelectedInstance?.Height,
                ExtraGameArgs = SplitArguments(SelectedInstance?.ExtraGameArgs),
                ExtraJvmArgs = LaunchJvmArgs(SelectedInstance),
                JavaPath = SelectedJavaChoice?.Path,
                ForceUpdate = ForceUpdate,
                // A friend's server, when "Play" was pressed on it, goes before the build's own.
                ServerAddress = _friendJoinAddress
                                ?? (joinServer && !string.IsNullOrWhiteSpace(ServerAddress) ? ServerAddress : null),
                ServerListName = ServerName,
                // Not written into a linked build's folder: that servers.dat belongs to the
                // other launcher, and quietly adding a server to it is exactly the kind of
                // pushiness the launcher should not have. Joining still works without it.
                ServerListAddress = string.IsNullOrWhiteSpace(ServerAddress) ||
                                    !string.IsNullOrWhiteSpace(SelectedInstance?.ExternalGameDirectory)
                    ? null
                    : ServerAddress,
                LanguageCode = Language == "en" ? "en_us" : "ru_ru"
            };

            Mark(_stageMods, LaunchStageState.Done, Localize("Launch_Done", "done"));
            var progress = new Progress<DownloadProgress>(OnLaunchDownload);
            var phase = new Progress<LaunchPhase>(OnLaunchPhase);

            Status = Localize("Status_Preparing", "Preparing…");
            var command = await _launch.PrepareAsync(versionId, account, settings, progress, phase);

            ApplyGpuPreference(command.FileName);

            Status = Localize("Status_StartingGame", "Starting Minecraft…");
            Mark(_stageStart, LaunchStageState.Done, Localize("Launch_Done", "done"));
            IsGameRunning = true;

            var playedInstance = SelectedInstance;
            var playedBefore = playedInstance?.LastPlayedAt;

            if (SelectedInstance is not null)
            {
                SelectedInstance.LastPlayedAt = DateTimeOffset.Now;
                _instances.Save(SelectedInstance);
                RefreshBuildListItem(SelectedInstance);
            }

            GameCrashNotice = string.Empty;
            ClearRollbackOffer();

            // The mods it starts on, kept lightly; they become "the state that worked" if it does.
            var states = await BeforeLaunchStateAsync(playedInstance);

            ApplyDiscordPresence(playing: true, joinServer);
            var playedFrom = DateTimeOffset.Now;
            BeginLocationTracking(playedFrom);
            var result = await LaunchAndReactAsync(command, settings);
            ApplyDiscordPresence(playing: false, joinServer: false);
            await AfterLaunchStateAsync(states, playedInstance, result);

            if (result.IsFailedLaunch)
            {
                // Java never ran, or died before the game began: nobody played. The build
                // keeps the "last played" it had and gains no session.
                ForgetFailedLaunch(playedInstance, playedBefore);
                EndLocationTracking();
            }
            else
            {
                RecordPlaytime(playedInstance, playedFrom);
            }

            Status = result.ExitCode == 0 && !result.IsFailedLaunch
                ? Localize("Status_GameClosed", "Minecraft closed")
                : GameCrashNotice;
            AppendConsole(result.StartError != Core.Launch.JavaStartError.None
                ? "--- Java could not be started ---"
                : $"--- Game exited with code {Core.Launch.NtStatus.Format(result.ExitCode)}{(result.IsFailedLaunch ? " before it started" : string.Empty)} ---");
        }
        catch (Exception ex)
        {
            Status = Localize("Error_Launch", "Launch failed: {0}", ex.Message);
            FailActiveStage();
            _ = ExplainDownloadFailureAsync(Localize("Net_WhatGame", "the game files"), ex);
            AppendConsole(ex.ToString());
        }
        finally
        {
            IsBusy = false;
            IsGameRunning = false;
            Progress = 0;

            if (ForceUpdate)
            {
                ForceUpdate = false;
            }
        }
    }

    [RelayCommand]
    private void OpenWebsite() => OpenUrl(ServerDefaults.Website);

    /// <summary>Opens an external link in the default browser.</summary>
    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Status = Localize("Error_OpenLink", "Failed to open the link: {0}", ex.Message);
        }
    }

    [RelayCommand]
    private void OpenGameFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(InstanceDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = InstanceDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Status = Localize("Error_OpenFolder", "Failed to open the folder: {0}", ex.Message);
        }
    }

    partial void OnShowSnapshotsChanged(bool value) => ApplyVersionFilter();

    partial void OnSelectedLoaderChanged(LoaderKind value)
    {
        if (!_applyingInstance && !IsProfileBuild && SelectedInstance is { } build && build.Loader != value)
        {
            build.LoaderVersion = null;
            SelectedLoaderVersion = null;
        }
        SyncInstance();

        if (!_applyingInstance)
        {
            OnPropertyChanged(nameof(IsBuildConfigured));
            CloseProjectIfBuildChanged();
            _ = LoadLoaderVersionsAsync();
            ScheduleBrowserReload();
        }
    }

    partial void OnSelectedVersionChanged(VersionSummary? value)
    {
        if (!_applyingInstance && !IsProfileBuild && SelectedInstance is { } build && value != null && build.VersionId != value.Id)
        {
            build.LoaderVersion = null;
            SelectedLoaderVersion = null;
        }
        SyncInstance();

        if (!_applyingInstance)
        {
            OnPropertyChanged(nameof(IsBuildConfigured));
            CloseProjectIfBuildChanged();
            _ = LoadLoaderVersionsAsync();
            ScheduleBrowserReload();
        }
    }

    partial void OnSelectedLoaderVersionChanged(LoaderVersion? value) => SyncInstance();

    partial void OnMaxMemoryMbChanged(decimal value)
    {
        SyncInstance();
        OnPropertyChanged(nameof(MemoryHint));
    }

    partial void OnMinMemoryMbChanged(decimal value) => SyncInstance();

    partial void OnSelectedInstanceChanged(Instance? value)
    {
        OnPropertyChanged(nameof(GameSettingsScopeLabel));
        RefreshBuildSharePanel();
        RefreshBuildStatesIfShown();
        if (value is null || _refreshingListItem)
        {
            return;
        }

        _applyingInstance = true;
        try
        {
            MaxMemoryMb = value.MaxMemoryMb;
            MinMemoryMb = value.MinMemoryMb;
            SelectedLoader = value.Loader;
            SelectedVersion = value.VersionId is null
                ? null
                : _allVersions.FirstOrDefault(v => v.Id == value.VersionId);
            ExtraGameArgs = value.ExtraGameArgs ?? string.Empty;
            Width = value.Width ?? 0;
            Height = value.Height ?? 0;
            InstanceNameEdit = value.Name;
        }
        finally
        {
            _applyingInstance = false;
        }

        // A mod's panel left open was worked out for the build that was selected before:
        // its version, and the list of what "Add" would bring, are not this build's.
        CloseProjectIfBuildChanged();

        OnPropertyChanged(nameof(BuildJvmArgs));
        OnPropertyChanged(nameof(BuildModCount));
        OnPropertyChanged(nameof(BuildModCountLabel));
        OnPropertyChanged(nameof(IsProfileBuild));
        OnPropertyChanged(nameof(IsNotProfileBuild));
        OnPropertyChanged(nameof(ProfileBuildHint));
        OnPropertyChanged(nameof(IsCatalogInstance));
        OnPropertyChanged(nameof(BuildStateLabel));
        OnPropertyChanged(nameof(CanRepairBuild));
        OnPropertyChanged(nameof(LastPlayedLabel));
        RaisePlaytimeLabels();
        RaisePresetState(buildChanged: true);
        RaiseBoostState(buildChanged: true);
        RefreshOtherInstances();
        OnScreenshotsBuildChanged();

        OnWorldsBuildChanged();

        ApplyServerFromInstance();

        _ = LoadLoaderVersionsAsync();
        ForgetModUpdates();

        // The packs are read off this thread: a build is selected while the window is
        // being put up, and opening every pack's archive there held the first frame.
        RefreshModList(PackRefresh.Background);
        RefreshBrowserInstallState();
        OnPropertyChanged(nameof(IsBuildConfigured));
        ScheduleBrowserReload();
        PersistSettings();
    }

    /// <summary>Writes the current editing values back into the selected instance.</summary>
    private void SyncInstance()
    {
        if (_applyingInstance || SelectedInstance is null)
        {
            return;
        }

        // Only real choices are written back. The pickers go empty on their own - a version
        // missing from the manifest, a loader list still loading - and writing that emptiness
        // into the build erased its version the moment it was selected.
        if (SelectedVersion is not null && !IsProfileBuild)
        {
            SelectedInstance.VersionId = SelectedVersion.Id;
        }

        if (!IsProfileBuild)
        {
            SelectedInstance.Loader = SelectedLoader;
        }

        if (SelectedLoaderVersion is not null && !IsProfileBuild)
        {
            SelectedInstance.LoaderVersion = SelectedLoaderVersion.Version;
        }
        else if (SelectedLoader == LoaderKind.Vanilla && !IsProfileBuild)
        {
            SelectedInstance.LoaderVersion = null;
        }
        SelectedInstance.MaxMemoryMb = (int)MaxMemoryMb;
        SelectedInstance.MinMemoryMb = (int)MinMemoryMb;
        SelectedInstance.ExtraGameArgs = string.IsNullOrWhiteSpace(ExtraGameArgs) ? null : ExtraGameArgs;
        SelectedInstance.Width = Width > 0 ? (int)Width : null;
        SelectedInstance.Height = Height > 0 ? (int)Height : null;

        try
        {
            _instances.Save(SelectedInstance);
        }
        catch (Exception ex)
        {
            Status = Localize("Error_SaveBuild", "Failed to save the build: {0}", ex.Message);
        }
    }

    partial void OnUsernameChanged(string value)
    {
        if (!_settingsLoading) _ = UpdateAvatarAsync(typing: true);
    }


    partial void OnCatalogUrlChanged(string value)
    {
        _catalog.CatalogUrl = value;

        // Only the catalog the launcher ships with has a known mirror. Falling back to it
        // for a hand-configured catalog would quietly load a different one than was asked for.
        _catalog.FallbackUrls = string.Equals(value, AppSettings.DefaultCatalogUrl, StringComparison.OrdinalIgnoreCase)
            ? AppSettings.CatalogMirrorUrls
            : Array.Empty<string>();
    }

    partial void OnSectionChanged(ShellSection value)
    {
        OnPropertyChanged(nameof(IsGameSection));
        OnPropertyChanged(nameof(IsBuildsSection));
        OnPropertyChanged(nameof(IsServerSection));
        OnPropertyChanged(nameof(IsConsoleSection));
        OnPropertyChanged(nameof(IsSettingsSection));
        OnPropertyChanged(nameof(IsSkinsSection));   // Skins
        OnPropertyChanged(nameof(IsModsSection));

        // Opening the page should show the current online count, not whatever the last
        // five-minute tick left behind.
        if (value == ShellSection.Server)
        {
            _ = RefreshServerStatusAsync();
        }
    }

    partial void OnLanguageChanged(string value)
    {
        _localization.Apply(value);
        LoadAfterLaunchOptions();
        ReloadLocalizedBrowserOptions();
        OnPropertyChanged(nameof(ServerJoinHint));
        OnPropertyChanged(nameof(ServerTileLine));
        OnPropertyChanged(nameof(DisplayedOnlineCaption));
        OnPropertyChanged(nameof(OnlineNowLabel));
        PersistSettings();
    }

    [RelayCommand]
    private void SelectSection(string? section)
    {
        if (Enum.TryParse<ShellSection>(section, ignoreCase: true, out var parsed))
        {
            Section = parsed;
        }
    }

    [ObservableProperty]
    private bool _isAvatarLoading;

    [RelayCommand]
    private Task RefreshAvatarAsync() => UpdateAvatarAsync(refresh: true);

    private async Task UpdateAvatarAsync(bool typing = false, bool refresh = false)
    {
        var previous = _avatarCts;
        using var current = new CancellationTokenSource();
        _avatarCts = current;
        previous?.Cancel();
        var token = current.Token;
        var username = Username.Trim();
        var source = SelectedSkinSource;

        try
        {
            if (source == SkinSource.Library)
            {
                PlayerSkin = _skins.WornLibrarySkin ?? _skins.Default;
                return;
            }
            if (!OfflineAuth.IsValidUsername(username))
            {
                PlayerSkin = _skins.Default;
                return;
            }

            var hit = _skins.TryFresh(username, source);
            PlayerSkin = hit ?? (refresh ? PlayerSkin : null) ?? _skins.Default;
            if (hit is not null && !refresh) return;

            IsAvatarLoading = true;
            var preview = await Task.Run(() => _skins.PeekCached(username, source), token);
            token.ThrowIfCancellationRequested();
            if (preview is not null)
            {
                PlayerSkin = preview;
                if (!refresh && _skins.TryFresh(username, source) is not null) return;
            }

            // Debounce only network lookups while typing. Cached and library skins
            // should change immediately, including the texture of a stationary model.
            if (typing) await Task.Delay(170, token);
            var skin = await Task.Run(() => _skins.GetSkinAsync(username, source, token, refresh), token);
            token.ThrowIfCancellationRequested();
            PlayerSkin = skin;
            AppendConsole(skin.IsDefault
                ? $"[skin] {username}: no skin found"
                : $"[skin] {username}: {skin.Source}, {(skin.IsSlim ? "slim" : "classic")}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppendConsole($"[skin] {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(current, _avatarCts))
            {
                _avatarCts = null;
                IsAvatarLoading = false;
            }
        }
    }

    private Task LoadLoaderVersionsAsync()
    {
        var key = (SelectedInstance, SelectedLoader, SelectedVersion?.Id);
        if (_loaderKey == key && _loaderFetch is { IsCompleted: false }) return _loaderFetch;
        _loaderKey = key;
        return _loaderFetch = FetchLoaderVersionsAsync();
    }

    private async Task FetchLoaderVersionsAsync()
    {
        // Changing the version and the loader in quick succession starts two of these.
        // Without superseding, both clear and both append, producing a merged list.
        var previousCts = _loaderVersionsCts;
        var cts = new CancellationTokenSource();
        _loaderVersionsCts = cts;
        previousCts?.Cancel();
        previousCts?.Dispose();

        // Captured before the list is cleared - reading it afterwards always gave null,
        // so the pinned loader build was silently replaced on every refresh.
        var previous = SelectedLoaderVersion;
        IsLoaderBusy = false;

        // The build's own loader version comes first. Going by "what was selected a moment
        // ago" alone gave a build that had just been selected the loader of the build
        // before it: a build made from a friend's code with Fabric 0.19.5 started on the
        // 0.19.2 of the player's old build, and its mods refused to load.
        var pinned = SelectedInstance?.LoaderVersion;

        LoaderVersions.Clear();
        SelectedLoaderVersion = null;

        if (SelectedLoader == LoaderKind.Vanilla || SelectedVersion is null)
        {
            return;
        }

        var loader = SelectedLoader;
        var versionId = SelectedVersion.Id;

        try
        {
            IsLoaderBusy = true;
            var versions = await _loaders.GetLoaderVersionsAsync(loader, versionId, cts.Token);

            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(pinned) && !versions.Any(v => v.Version == pinned))
                LoaderVersions.Add(new LoaderVersion(pinned, false));
            foreach (var version in versions)
            {
                LoaderVersions.Add(version);
            }

            SelectedLoaderVersion = LoaderVersions.FirstOrDefault(v => v.Version == pinned)
                                    ?? LoaderVersions.FirstOrDefault(v => v.Version == previous?.Version)
                                    ?? LoaderVersions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                Status = Localize("Error_LoaderVersions", "Failed to load {0} versions: {1}", loader, ex.Message);
            }
        }
        finally
        {
            // Only the current run owns the busy flag.
            if (_loaderVersionsCts == cts)
            {
                IsLoaderBusy = false;
            }
        }
    }


    private void ApplyVersionFilter()
    {
        // The build's own version, when the picker is still empty: the build can now be on
        // screen before the manifest has loaded, and falling back to "the newest release"
        // here would write that release into the build.
        var selectedId = SelectedVersion?.Id ?? (IsProfileBuild ? null : SelectedInstance?.VersionId);

        var filtered = _allVersions.Where(IsVersionVisible).ToList();

        Versions.Clear();
        foreach (var version in filtered)
        {
            Versions.Add(version);
        }

        SelectedVersion = selectedId is not null
            ? Versions.FirstOrDefault(v => v.Id == selectedId)
              ?? _allVersions.FirstOrDefault(v => v.Id == selectedId)
              ?? Versions.FirstOrDefault()
            : Versions.FirstOrDefault();
    }

    private bool IsVersionVisible(VersionSummary version) => version.Type switch
    {
        "release" => !IsOldRelease(version.Id) || ShowOldReleases,
        "snapshot" => ShowSnapshots,
        "old_beta" => ShowBeta,
        "old_alpha" => ShowAlpha,
        _ => false
    };

    /// <summary>
    /// Reports a failure raised while the window was starting up. The app stays open so the
    /// message is readable instead of disappearing with the process.
    /// </summary>
    /// <summary>Lets the start splash finish: the main screen has what it needs to be looked at.</summary>
    [ObservableProperty]
    private bool _isStartupReady;

    public void ReportStartupFailure(Exception ex)
    {
        IsStartupReady = true;

        // The start will not reach its own save; what was asked for meanwhile is written
        // now - unless it failed while the stored values were still being copied in, when
        // a save would be of half of them.
        _settingsHeld = false;

        if (_settingsLoading)
        {
            _settingsLoading = false;
            _settingsOwed = false;
        }

        FlushSettings();
        Status = Localize("Error_Startup", "Startup failed: {0}", ex.Message);
        AppendConsole($"[startup] {ex}");
        FlushLauncherLog();
    }

    /// <summary>Reports a failure from a view event handler that has no other channel.</summary>
    public void ReportUiFailure(Exception ex)
    {
        Status = Localize("Error_Ui", "Something went wrong: {0}", ex.Message);
        AppendConsole($"[ui] {ex}");
    }

    /// <summary>
    /// True while <see cref="InitializeAsync"/> is copying the stored settings into the
    /// properties. Every property that differs from its default asks for a save as it is
    /// set, and each of those saves used to write a file that was only half the player's:
    /// the fields not yet copied went out as defaults.
    /// </summary>
    private bool _settingsLoading;

    /// <summary>
    /// Puts a save that is still waiting on disk. Called where the launcher may not get
    /// another chance: on exit, on hiding to the tray, before the game is started.
    /// </summary>
    public void FlushSettings()
    {
        // Closing during the first disk scan must not persist an empty selection
        // over the saved build before its definition has arrived.
        if (_settingsHeld && _localBuilds is not null && SelectedInstance is null) return;
        if (_settingsOwed)
        {
            // Asked for while the start was still holding its saves, and the launcher is
            // leaving, hiding or starting the game before the start got to its own.
            _settingsOwed = false;
            PersistSettings(now: true);
            return;
        }

        try
        {
            _settings.Flush();
        }
        catch (Exception ex)
        {
            Status = Localize("Error_SaveSettings", "Could not save settings: {0}", ex.Message);
        }
    }

    /// <summary>
    /// True from the first line of <see cref="InitializeAsync"/> to its last save. A start
    /// selects a build, loads the version list, picks a loader - each asks for a save, and
    /// each save in between is of a launcher that is not done starting: the version it
    /// would write is not known yet. They are owed instead (<see cref="_settingsOwed"/>)
    /// and paid by the one save the start ends with, or by <see cref="FlushSettings"/> if
    /// the launcher is closed, hidden or sent to start the game before that.
    /// </summary>
    private bool _settingsHeld;

    private bool _settingsOwed;

    /// <param name="now">Write before returning, instead of shortly and together with the saves that follow.</param>
    private void PersistSettings(bool now = false)
    {
        // The data has been moved and this process is about to restart: a save now
        // would recreate settings.json in the abandoned folder.
        if (_dataMoved || _settingsLoading)
        {
            return;
        }

        if (_settingsHeld && !now)
        {
            _settingsOwed = true;
            return;
        }

        var settings = new AppSettings
        {
            Username = Username,
            ShowSnapshots = ShowSnapshots,
            CatalogUrl = string.IsNullOrWhiteSpace(CatalogUrl) ? null : CatalogUrl,
            ServerStatsUrl = string.IsNullOrWhiteSpace(ServerStatsUrl) ? null : ServerStatsUrl,
            Language = Language,
            ShowDeveloperConsole = ShowDeveloperConsole,
            OwnerTools = ShowOwnerTools,
            SelectedInstanceId = SelectedInstance?.Id,

            Nicknames = Nicknames.ToList(),
            DismissedBuildIds = _dismissedBuildIds.ToList(),
            ImportSuggestionDismissed = ImportSuggestionDismissed,
            BuildShareAccepted = _buildShareAccepted,
            ImportScanEmptyAt = _importScanEmptyAt,
            AnimatedBackground = AnimatedBackground,
            ModUpdateOffers = ModUpdateOffers.ToString(),
            SeasonalLook = SeasonalLook,
            SeasonGreetingClosed = _seasonGreetingClosed,
            AnimationFps = AnimationFps,
            UiScale = UiScale,
            PreferDiscreteGpu = PreferDiscreteGpu,
            ModsSort = ModsSort.ToString(),
            FriendsTab = FriendsTab.ToString(),
            Theme = Theme,
            Accent = Accent,
            DiscordPresence = DiscordPresence,
            StreamerMode = StreamerMode,
            ReportTelegram = STlauncher.Core.Diagnostics.ReportContact.Normalize(ReportTelegram) ?? string.Empty,
            PrepareAhead = PrepareAhead,
            SafeModeRestore = _safeModeRestore.ToList(),
            UsageStats = UsageStats,
            InstallId = _installId,
            BuildChangeLines = HasPendingBuildSync ? new List<string>() : BuildChangeLines.ToList(),
            BuildChangeTitle = HasPendingBuildSync || string.IsNullOrEmpty(BuildChangeTitle) ? null : BuildChangeTitle,
            LastSeenVersion = _lastSeenVersion,
            SkinSource = SelectedSkinSource.ToString(),
            ShowOldReleases = ShowOldReleases,
            ShowBeta = ShowBeta,
            ShowAlpha = ShowAlpha,
            JavaPath = SelectedJavaChoice?.Path,
            AfterLaunch = AfterLaunch,
            ForceUpdate = ForceUpdate,
            ShareFiles = ShareFiles,
            BackupsEnabled = BackupsEnabled,
            BackupsBeforeLaunch = BackupsBeforeLaunch,
            BackupsDaily = BackupsDaily,
            BackupsBeforeModChanges = BackupsBeforeModChanges,
            BackupsMaxCount = (int)BackupsMaxCount,
            BackupsMaxTotalMb = (int)BackupsMaxTotalMb,
            BackupsDirectory = string.IsNullOrWhiteSpace(_backupDirectoryOverride) ? null : _backupDirectoryOverride,

            // Legacy global fields, kept so older settings files can be migrated into an instance.
            SelectedVersionId = SelectedVersion?.Id,
            Loader = SelectedLoader,
            LoaderVersion = SelectedLoaderVersion?.Version,
            MaxMemoryMb = (int)MaxMemoryMb,
            MinMemoryMb = (int)MinMemoryMb,
            ServerName = ServerName,
            ServerAddress = string.IsNullOrWhiteSpace(ServerAddress) ? null : ServerAddress
        };

        try
        {
            // One write for a burst of changes, off this thread: a build switch alone
            // asks for a save from half a dozen handlers.
            _settings.SaveSoon(settings);

            if (now)
            {
                _settings.Flush();
            }
        }
        catch (Exception ex)
        {
            // Settings are persisted from a dozen property handlers and from startup.
            // Letting an IOException escape an async void handler used to take the whole
            // app down with no diagnostic.
            Status = Localize("Error_SaveSettings", "Could not save settings: {0}", ex.Message);
        }
    }
}
