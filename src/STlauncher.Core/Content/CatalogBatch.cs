using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using STlauncher.Core.Instances;
using STlauncher.Core.Loaders;
using STlauncher.Core.Storage;

namespace STlauncher.Core.Content;

public sealed record CatalogFile(CatalogItem Item, string RelativePath, string? Version, bool Downloaded);

/// <summary>Resolve and stage in parallel. Publish the profile once, inside the rename rollback boundary.</summary>
public sealed class CatalogBatch : IDisposable
{
    private readonly StagedFiles _stage;
    private readonly List<CatalogFile> _ready = new();
    private readonly List<string> _warnings = new();

    public CatalogBatch(string directory) => _stage = new StagedFiles(directory);
    public IReadOnlyList<CatalogFile> Ready => _ready;
    public IReadOnlyList<string> Warnings => _warnings;

    public static bool KeepAcceptedVersion(Instance instance, bool pending)
        => pending || instance.CatalogHeld || !string.IsNullOrEmpty(instance.DeclinedCatalogOffer);

    public static IEnumerable<string> MissingRequired(Instance instance, string directory)
    {
        foreach (var id in instance.RequiredCatalogItems)
            if (instance.EnabledCatalogItems.Contains(id, StringComparer.OrdinalIgnoreCase) &&
                !instance.InstalledMods.Any(m => m.Source == ModSource.Catalog &&
                    string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
                yield return id;

        foreach (var mod in instance.InstalledMods)
            if (mod.Source == ModSource.Catalog && mod.Required && !mod.DisabledByUser &&
                !File.Exists(Path.Combine(directory, mod.Folder ?? "mods", mod.FileName)))
                yield return mod.FileName;
    }

    public async Task PrepareAsync(CatalogInstaller installer, IReadOnlyList<CatalogItem> items,
        string directory, string? version, LoaderKind loader, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new CatalogFile?[items.Count];
        var errors = new string?[items.Count];
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(Enumerable.Range(0, items.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (i, ct) =>
            {
                var item = items[i];
                try
                {
                    var resolved = await installer.ResolveAsync(item, directory, version, loader, ct).ConfigureAwait(false);
                    var download = resolved.Download ?? throw new IOException(resolved.Error);
                    var relative = Path.GetRelativePath(directory, download.DestinationPath);
                    if (!RelativePath.IsSafe(relative) || Directory.Exists(download.DestinationPath))
                        throw new InvalidDataException(relative);
                    lock (destinations)
                    {
                        if (!destinations.Add(relative)) throw new InvalidDataException($"Duplicate destination: {relative}");
                    }
                    var needed = !installer.Downloader.IsValid(download);
                    if (needed)
                    {
                        var destination = Path.Combine(_stage.Incoming, relative);
                        var prepared = installer.Downloader.Prepared;
                        if (prepared != null && prepared.Has(download))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                            File.Copy(prepared.PathFor(download), destination);
                        }
                        else await installer.Downloader.StageAsync(download, destination, ct).ConfigureAwait(false);
                    }
                    results[i] = new CatalogFile(item, relative, resolved.Version, needed);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    errors[i] = $"{item.Name}: {ex.Message}";
                }
                progress?.Report(item.Name);
            }).ConfigureAwait(false);

        var required = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            if (errors[i] is { } error) (items[i].Required ? required : _warnings).Add(error);
        }
        if (required.Count > 0) throw new IOException(string.Join(Environment.NewLine, required));
        _ready.AddRange(results.OfType<CatalogFile>());
    }

    public void Commit(IEnumerable<string> removed, Action save)
    {
        var keep = Ready.Select(f => f.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _stage.Commit(Ready.Where(f => f.Downloaded).Select(f => f.RelativePath),
            removed.Where(path => !keep.Contains(path)), save);
    }

    public void Dispose() => _stage.Dispose();
}
