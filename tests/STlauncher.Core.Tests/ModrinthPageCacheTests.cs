using STlauncher.Core.Loaders;
using STlauncher.Core.Mods;

namespace STlauncher.Core.Tests;

public sealed class ModrinthPageCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("stlauncher-catalog-").FullName;
    private readonly ModrinthPageCache _cache = new("1.21.11", LoaderKind.Fabric, ProjectTypes.Mod, 20);
    private readonly ModSearchPage _page = new(
        new[] { new ModSearchResult("example", "demo", "Demo", "A mod", null, 42, "Demo") }, 57);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void CacheSeparatesVersionsLoadersAndKinds()
    {
        _cache.Write(_root, _page);
        var page = _cache.Read(_root);
        Assert.Equal(57, page!.TotalHits);
        Assert.Equal("demo", Assert.Single(page.Items).Slug);
        Assert.Null((_cache with { GameVersion = "1.20" }).Read(_root));
        Assert.Null((_cache with { Loader = LoaderKind.Forge }).Read(_root));
        Assert.Null((_cache with { Kind = ProjectTypes.Shader }).Read(_root));
        Assert.Null((_cache with { Limit = 10 }).Read(_root));
    }

    [Fact]
    public void CorruptExpiredAndEmptyPagesAreMisses()
    {
        _cache.Write(_root, new ModSearchPage(Array.Empty<ModSearchResult>(), 0));
        Assert.Null(_cache.Read(_root));
        _cache.Write(_root, _page);
        var path = Directory.GetFiles(_root, "*.json", SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-11));
        Assert.Null(_cache.Read(_root));
        File.WriteAllText(path, "{");
        Assert.Null(_cache.Read(_root));
    }
}
