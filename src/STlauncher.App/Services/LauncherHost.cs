using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using STlauncher.App.ViewModels;
using STlauncher.Core;
using STlauncher.Core.Assets;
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
using STlauncher.Core.Versions;

namespace STlauncher.App.Services;

public static class LauncherHost
{
    public static IServiceProvider Build()
    {
        var services = new ServiceCollection();

        var paths = LauncherPaths.Default();
        paths.EnsureCreated();
        services.AddSingleton(paths);

        var settingsService = new SettingsService(paths);
        services.AddSingleton(settingsService);
        var startupSettings = settingsService.Load();

        services.AddLogging(builder =>
        {
#if DEBUG
            builder.AddDebug();
#endif
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // Mod files from Modrinth and CurseForge through the owner's server when the direct
        // route is blocked; nothing else ever goes that way. See docs/mirror.md.
        services.AddSingleton(provider => new CdnFallback(
            AppSettings.SecondMirrorUrl,
            provider.GetService<ILogger<CdnFallback>>()));

        services.AddSingleton(provider =>
        {
            // Follows the system proxy as it changes, recycles connections, trusts what
            // Windows trusts: all of it lives in one place with its reasons.
            var handler = new CdnFallbackHandler(provider.GetRequiredService<CdnFallback>())
            {
                InnerHandler = LauncherHttp.CreateHandler()
            };

            // Long enough for a large asset download, short enough that a stalled API
            // request cannot hang the UI for half an hour.
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };

            // Modrinth's API expects a descriptive agent identifying the app and a contact.
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "STlauncher/0.7.2 (+https://github.com/moh1topuk-jpg/STlauncher)");

            return client;
        });

        services.AddSingleton<MetadataClient>();
        services.AddSingleton<VerifiedFileCache>();
        services.AddSingleton(new STlauncher.Core.Storage.SharedFileStore(paths) { Enabled = startupSettings.ShareFiles });
        // "Prepare in advance": files fetched ahead, which every download looks at first.
        services.AddSingleton(new PreparedFiles(paths));
        services.AddSingleton(provider => new DownloadClient(
            provider.GetRequiredService<HttpClient>(),
            provider.GetService<ILogger<DownloadClient>>(),
            cache: provider.GetRequiredService<VerifiedFileCache>(),
            sharedFiles: provider.GetRequiredService<STlauncher.Core.Storage.SharedFileStore>())
        {
            Prepared = provider.GetRequiredService<PreparedFiles>()
        });
        services.AddSingleton<VersionService>();
        services.AddSingleton<AssetService>();
        services.AddSingleton<JavaManager>();
        services.AddSingleton<GameLauncher>();
        services.AddSingleton<LoaderService>();
        services.AddSingleton<ModrinthClient>();
        services.AddSingleton<ModManager>();
        services.AddSingleton<ModpackInstaller>();
        services.AddSingleton<ContentCatalogService>();
        services.AddSingleton<STlauncher.Core.Server.ServerStatsClient>();
        services.AddSingleton<CatalogInstaller>();
        services.AddSingleton<LaunchService>();
        services.AddSingleton<STlauncher.Core.Skins.InGameSkin>();
        services.AddSingleton<SkinService>();
        services.AddSingleton<RemoteImageService>();
        services.AddSingleton<TranslationService>();
        services.AddSingleton<LocalizationService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<STlauncher.Core.Diagnostics.NetworkDiagnostics>();
        services.AddSingleton<InstanceManager>();
        services.AddSingleton<InstanceBackupService>();
        services.AddSingleton<STlauncher.Core.Import.InstanceImporter>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<DiscordPresenceService>();
        services.AddSingleton<UsageReporter>();
        services.AddSingleton<SupportReportSender>();
        services.AddSingleton<DreamDisplaysFiles>();

        // CurseForge: the second mod source, asked through the mirror that holds the API key.
        services.AddSingleton(provider => new CurseForgeClient(
            provider.GetRequiredService<HttpClient>(),
            provider.GetRequiredService<DownloadClient>())
        {
            BaseUrl = AppSettings.DefaultCurseForgeUrl
        });

        // My server: hosting a server for friends, and the friends' servers a player joins.
        services.AddSingleton<STlauncher.Core.Hosting.HostedServerStore>();
        services.AddSingleton<STlauncher.Core.Hosting.ServerInstaller>();
        services.AddSingleton<STlauncher.Core.Hosting.ServerJava>();
        services.AddSingleton<STlauncher.Core.Hosting.ServerRunner>();
        services.AddSingleton<STlauncher.Core.Friends.FriendServerStore>();
        services.AddSingleton<HostingServices>();

        services.AddTransient<MainWindowViewModel>();

        return services.BuildServiceProvider();
    }
}