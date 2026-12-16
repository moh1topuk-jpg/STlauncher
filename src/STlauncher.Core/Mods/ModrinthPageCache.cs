using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using STlauncher.Core.Instances;
using STlauncher.Core.Loaders;

namespace STlauncher.Core.Mods;

/// <summary>Only the unfiltered opening page. One slot per kind, no search terms on disk.</summary>
public sealed record ModrinthPageCache(string GameVersion, LoaderKind Loader, string Kind, int Limit)
{
    private sealed record Entry(ModrinthPageCache Key, ModSearchPage Page);
    private string FilePath(string root) => Path.Combine(root, "cache", "catalog", Kind switch
    {
        ProjectTypes.Mod => "mods.json",
        ProjectTypes.ResourcePack => "resourcepacks.json",
        ProjectTypes.Shader => "shaders.json",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    });

    public ModSearchPage? Read(string root)
    {
        try
        {
            var file = new FileInfo(FilePath(root));
            if (!file.Exists || file.Length > 1024 * 1024 ||
                DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromMinutes(10)) return null;
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(file.FullName));
            if (entry?.Key != this || entry.Page?.Items is not { Count: > 0 } items || items.Count > Limit ||
                items.Any(m => m is null || m.Source != ModSource.Modrinth || string.IsNullOrWhiteSpace(m.ProjectId) ||
                    m.Slug is null || m.Title is null || m.Description is null || m.Categories is null)) return null;
            return entry.Page;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Write(string root, ModSearchPage page)
    {
        if (page.Items.Count == 0) return;
        try { AtomicFile.WriteAllText(FilePath(root), JsonSerializer.Serialize(new Entry(this, page))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }
}
