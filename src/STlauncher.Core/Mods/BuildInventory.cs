using System;
using System.Collections.Generic;
using STlauncher.Core.Content;
using STlauncher.Core.Instances;

namespace STlauncher.Core.Mods;

/// <summary>A single pass over a build. Reading files and applying records are separate
/// so the startup worker never mutates an instance bound to the UI.</summary>
public sealed class BuildInventory
{
    private readonly HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<InstalledMod> Mods { get; }
    public IReadOnlyList<InstalledMod> Shaders { get; }

    public BuildInventory(ModManager manager, string directory)
    {
        Mods = manager.ListMods(directory);
        Shaders = manager.ListPacks(directory, CatalogPlacement.ShaderPacksFolder);
        Index(Mods);
        Index(Shaders);
        Index(manager.ListPacks(directory, CatalogPlacement.ResourcePacksFolder));
    }

    private void Index(IReadOnlyList<InstalledMod> items)
    {
        foreach (var file in items)
            _present.Add(file.Folder + "/" + file.FileName);
    }

    public int RemoveMissing(List<InstalledModRecord> records) => records.RemoveAll(record =>
        !(record.Source == ModSource.Catalog && record.Required) &&
        !_present.Contains((record.Folder ?? ModManager.ModsFolderName) + "/" + record.FileName));
}
