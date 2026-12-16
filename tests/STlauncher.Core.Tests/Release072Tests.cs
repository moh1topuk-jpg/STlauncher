using System.IO.Compression;
using System.Net;
using STlauncher.Core.Backups;
using STlauncher.Core.Content;
using STlauncher.Core.Http;
using STlauncher.Core.Instances;
using STlauncher.Core.Loaders;
using STlauncher.Core.Metadata;
using STlauncher.Core.Mods;
using STlauncher.Core.Server;
using STlauncher.Core.Versions;

namespace STlauncher.Core.Tests;

public sealed class Release072Tests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("st072-").FullName;
    private string FileAt(string relative, string content = "old")
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose() => Directory.Delete(root, true);

    private sealed class Handler(Func<Uri, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request.RequestUri!)) });
    }

    [Fact]
    public void ReturnHomePreservesServiceFilesAndChecksConflicts()
    {
        var home = Path.Combine(root, "home");
        var other = Path.Combine(root, "other");
        var pointer = Path.Combine(home, DataLocation.PointerFileName);
        var level = FileAt("home/instances/world/level.dat");
        var log = FileAt("home/logs/file");
        void Switch(string? target) => DataLocation.Write(pointer, target);
        DataDirectoryMover.Relocate(home, other, home, Switch);
        Assert.Equal(other, DataLocation.Resolve(pointer, home));
        var conflict = FileAt("home/instances/local");
        Assert.Throws<InvalidOperationException>(() => DataDirectoryMover.Relocate(other, home, home, Switch));
        File.Delete(conflict);
        Directory.Delete(Path.GetDirectoryName(conflict)!);
        DataDirectoryMover.Relocate(other, home, home, Switch);
        Assert.False(File.Exists(pointer));
        Assert.Equal("old", File.ReadAllText(level));
        Assert.True(File.Exists(log));
    }

    [Fact]
    public void FailedPointerSwitchKeepsOriginal()
    {
        var level = FileAt("home/saves/world");
        Assert.Throws<IOException>(() => DataDirectoryMover.Relocate(Path.Combine(root, "home"),
            Path.Combine(root, "other"), Path.Combine(root, "home"), _ => throw new IOException()));
        Assert.Equal("old", File.ReadAllText(level));
    }

    [Fact]
    public void RestoreFailureAfterFirstEntryLeavesWorldIntact()
    {
        var world = FileAt("game/saves/level.dat");
        var zip = Path.Combine(root, "test.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("saves/level.dat").Open())) writer.Write("new");
            archive.CreateEntry("saves/../config/invalid");
        }
        Assert.Throws<InvalidDataException>(() => new InstanceBackupService().Restore(zip,
            Path.Combine(root, "game"), RestoreScope.Everything));
        Assert.Equal("old", File.ReadAllText(world));
        Assert.Empty(Directory.GetDirectories(Path.Combine(root, "game"), ".staging-*"));
    }

    [Fact]
    public void DamagedStoredEntryWithUnchangedSizeDoesNotReplaceWorld()
    {
        var world = FileAt("game/saves/level.dat");
        var zip = Path.Combine(root, "broken.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var stream = archive.CreateEntry("saves/level.dat", CompressionLevel.NoCompression).Open())
            stream.Write("world-data"u8);

        var bytes = File.ReadAllBytes(zip);
        var index = bytes.AsSpan().IndexOf("world-data"u8);
        Assert.True(index >= 0);
        bytes[index] ^= 1;
        File.WriteAllBytes(zip, bytes);
        Assert.Throws<InvalidDataException>(() => new InstanceBackupService().Restore(zip,
            Path.Combine(root, "game"), RestoreScope.Worlds));
        Assert.Equal("old", File.ReadAllText(world));
    }

    [Fact]
    public async Task CatalogFileCannotReplaceADirectory()
    {
        var file = FileAt("mods/conflict.jar/keep");
        using var http = new HttpClient(new Handler(_ => "data"));
        using var batch = new CatalogBatch(root);
        await Assert.ThrowsAsync<IOException>(() => batch.PrepareAsync(Installer(http),
            [Item("conflict")], root, "1", LoaderKind.Fabric));
        Assert.Equal("old", File.ReadAllText(file));
    }

    private static CatalogItem Item(string id, bool required = true) => new()
    {
        Name = id, Id = id, Required = required,
        Source = new CatalogSource { Kind = CatalogSourceKind.Direct, Url = $"https://test.invalid/{id}.jar" }
    };

    private static CatalogInstaller Installer(HttpClient http) =>
        new(new DownloadClient(http, maxAttempts: 1), new ModrinthClient(http));

    private sealed class ConcurrentDownloads : HttpMessageHandler
    {
        private int _inFlight;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Maximum { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var count = Interlocked.Increment(ref _inFlight);
            lock (_started) Maximum = Math.Max(Maximum, count);
            if (count == 4) _started.TrySetResult();
            await _started.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            Interlocked.Decrement(ref _inFlight);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("new") };
        }
    }

    [Fact]
    public async Task FourParallelDownloadsKeepTheCatalogOrder()
    {
        var handler = new ConcurrentDownloads();
        using var http = new HttpClient(handler);
        using var batch = new CatalogBatch(root);
        var items = Enumerable.Range(0, 28).Select(i => Item($"mod-{i}")).ToArray();
        await batch.PrepareAsync(Installer(http), items, root, "1", LoaderKind.Fabric);
        Assert.Equal(4, handler.Maximum);
        Assert.Equal(items, batch.Ready.Select(file => file.Item));
        batch.Commit([], () => { });
        Assert.Equal(28, Directory.GetFiles(Path.Combine(root, "mods")).Length);
    }

    [Fact]
    public async Task MandatoryFailurePublishesNothing()
    {
        var old = FileAt("mods/old.jar");
        using var http = new HttpClient(new Handler(uri => uri.AbsolutePath == "/bad.jar" ? throw new HttpRequestException() : "new"));
        using var batch = new CatalogBatch(root);
        var error = await Assert.ThrowsAsync<IOException>(() => batch.PrepareAsync(Installer(http),
            [Item("good"), Item("bad")], root, "1", LoaderKind.Fabric));
        Assert.Contains("bad", error.Message);
        Assert.False(File.Exists(Path.Combine(root, "mods/good.jar")));
        Assert.Equal("old", File.ReadAllText(old));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionalFailureAndProfileCommitRollback(bool failSave)
    {
        var old = FileAt("mods/old.jar");
        using var http = new HttpClient(new Handler(uri => uri.AbsolutePath == "/bad.jar" ? throw new HttpRequestException() : "new"));
        using var batch = new CatalogBatch(root);
        await batch.PrepareAsync(Installer(http), [Item("good"), Item("bad", false)], root, "1", LoaderKind.Fabric);
        Assert.Single(batch.Warnings);
        void Commit() => batch.Commit(["mods/old.jar"], () => { if (failSave) throw new IOException(); });
        if (failSave) Assert.Throws<IOException>(Commit);
        else Commit();
        Assert.Equal(failSave, File.Exists(old));
        Assert.Equal(!failSave, File.Exists(Path.Combine(root, "mods/good.jar")));
    }

    [Fact]
    public void MissingRequiredFilesStayBlockedOfflineUntilInstalled()
    {
        var build = new Instance { EnabledCatalogItems = ["required"], RequiredCatalogItems = ["required"] };
        Assert.Equal("required", Assert.Single(CatalogBatch.MissingRequired(build, root)));
        build.InstalledMods.Add(new InstalledModRecord { Source = ModSource.Catalog, Id = "required", Required = true, FileName = "r.jar" });
        Assert.Equal("r.jar", Assert.Single(CatalogBatch.MissingRequired(build, root)));
        FileAt("mods/r.jar");
        Assert.Empty(CatalogBatch.MissingRequired(build, root));
    }

    [Fact]
    public void RefusalIsHonouredWhenTheBannerCloses()
    {
        var build = new Instance { DeclinedCatalogOffer = "mod-v2" };
        Assert.True(CatalogBatch.KeepAcceptedVersion(build, false));
        build.DeclinedCatalogOffer = null;
        Assert.False(CatalogBatch.KeepAcceptedVersion(build, false));
        Assert.True(CatalogBatch.KeepAcceptedVersion(build, true));
    }

    [Theory]
    [InlineData("<html>maintenance</html>")]
    [InlineData("{}")]
    [InlineData("""{"versions":[]}""")]
    public async Task InvalidResponsePreservesPreviousManifestAndProfile(string body)
    {
        const string good = """{"versions":[{"id":"ok","url":"https://test.invalid/ok"}]}""";
        var path = FileAt("meta/version_manifest_v2.json", good);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        var profile = FileAt("versions/ok/ok.json");
        using var http = new HttpClient(new Handler(_ => body));
        var client = new MetadataClient(http, new LauncherPaths(root));
        Assert.Equal("ok", Assert.Single((await client.GetVersionManifestAsync()).Versions).Id);
        Assert.Equal(good, File.ReadAllText(path));
        await Assert.ThrowsAnyAsync<Exception>(() => client.DownloadVersionJsonAsync("ok", "https://test.invalid/ok"));
        Assert.Equal("old", File.ReadAllText(profile));
    }

    [Fact]
    public async Task InvalidManagedVersionIsRepairedButUnknownProfileIsKept()
    {
        using var http = new HttpClient(new Handler(uri => uri.Host == "test.invalid"
            ? """{"id":"ok","mainClass":"game"}"""
            : """{"versions":[{"id":"ok","url":"https://test.invalid/ok"}]}"""));
        var paths = new LauncherPaths(root);
        var service = new VersionService(new MetadataClient(http, paths), paths);
        FileAt("versions/ok/ok.json", "<html>");
        var custom = FileAt("versions/custom/custom.json", "broken");
        await service.ResolveAsync("ok");
        Assert.Contains("game", File.ReadAllText(paths.VersionJsonPath("ok")));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => service.ResolveAsync("custom"));
        Assert.Equal("broken", File.ReadAllText(custom));
    }

    [Fact]
    public async Task CacheWriteFailureStillReturnsLiveCatalog()
    {
        FileAt("meta");
        using var http = new HttpClient(new Handler(_ => """{"name":"ok"}"""));
        var service = new ContentCatalogService(http, new LauncherPaths(root)) { CatalogUrl = "https://test.invalid/catalog" };
        Assert.Equal("ok", (await service.LoadAsync()).Catalog?.Name);
    }

    [Fact]
    public void StatisticsUseSeparateAddressesAndClocks()
    {
        var now = DateTimeOffset.UtcNow;
        var data = new ServerStatsSnapshot
        {
            UpdatedAt = now,
            Server = new() { Address = "MC.showtime.su:25565" },
            Summary = new() { Peak = 50, UpdatedAt = now.AddDays(-2) },
            Launcher = new() { UpdatedAt = now.AddDays(-1) }
        };
        var age = TimeSpan.FromHours(6);
        Assert.True(data.Matches("mc.showtime.su"));
        Assert.False(data.Matches("mc.showtime.su:25566"));
        Assert.Null(data.SummaryFor("mc.showtime.su", age, now));
        Assert.False(data.HasFreshUsage(age, now));
        data.Summary.UpdatedAt = now;
        Assert.Null(data.SummaryFor("other", age, now));
        Assert.Equal(50, data.SummaryFor("mc.showtime.su", age, now)?.Peak);
        Assert.False(ServerPinger.Parse("{}").HasOnline);
        Assert.True(ServerPinger.Parse("""{"players":{"online":0}}""").HasOnline);
    }

    [Fact]
    public async Task CacheCannotCrossCollectors()
    {
        using var http = new HttpClient(new Handler(_ => "{}"));
        var client = new ServerStatsClient(http, new LauncherPaths(root)) { StatsUrl = "https://a.invalid/" };
        await client.LoadAsync();
        Assert.NotNull(client.ReadCache());
        client.StatsUrl = "https://b.invalid/";
        Assert.Null(client.ReadCache());
    }

    private sealed class Sink : IProgress<DownloadProgress>
    {
        public List<int> Steps { get; } = new();
        public void Report(DownloadProgress progress) => Steps.Add(progress.Completed);
    }

    [Fact]
    public async Task WarmCacheCoalescesProgressAndAlwaysReportsCompletion()
    {
        using var http = new HttpClient(new Handler(_ => throw new Exception("unexpected request")));
        var client = new DownloadClient(http);
        var items = Enumerable.Range(0, 300).Select(i => new DownloadItem("https://test.invalid", FileAt($"files/{i}"))).ToList();
        var sink = new Sink();
        var result = await client.DownloadAllAsync(items, sink);
        Assert.Equal(0, result.Failed);
        Assert.True(sink.Steps.Count < items.Count);
        Assert.Equal(items.Count, sink.Steps.Last());
        Assert.True(sink.Steps.SequenceEqual(sink.Steps.Order()));
    }
}
