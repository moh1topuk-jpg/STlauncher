using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using STlauncher.Core.Instances;
using STlauncher.Core.Mods;
using STlauncher.Core.Server;

namespace STlauncher.App.ViewModels;

public partial class MainWindowViewModel
{
    private sealed record LocalBuilds(IReadOnlyList<Instance> Builds, StartupSelection? Selection);
    private sealed record StartupSelection(Instance Build, BuildInventory? Inventory, Exception? ScanError);

    private Task<LocalBuilds>? _localBuilds;
    private Task<ServerHistoryStore>? _localHistory;

    // Run disk reads alongside window construction, before the first splash frame.
    // No controls, observable collections or live selection are touched on a worker.
    internal void WarmUpLocalData(string? selectedId)
    {
        _localBuilds ??= Task.Run(() => ReadLocalBuilds(selectedId));
        _localHistory ??= Task.Run(() => new ServerHistoryStore(
            System.IO.Path.Combine(_paths.Root, "server-history.json")));
    }

    private LocalBuilds ReadLocalBuilds(string? selectedId)
    {
        var builds = _instances.List();
        var remembered = builds.FirstOrDefault(i => i.Id == selectedId);
        return new(builds, remembered is null ? null : ScanBuild(remembered));
    }

    private StartupSelection ScanBuild(Instance remembered)
    {
        try
        {
            var files = new BuildInventory(_mods, _instances.GameDirectory(remembered));
            return new(remembered, files, null);
        }
        catch (Exception ex)
        {
            // An unreadable directory must not turn into an empty inventory and erase records.
            return new(remembered, null, ex);
        }
    }

    private async Task LoadLocalBuildsAsync(string? selectedId)
    {
        WarmUpLocalData(selectedId);
        var local = await _localBuilds!;
        _localBuilds = null;
        _allInstances.AddRange(local.Builds);
        if (local.Selection is { } selection) ApplyStartupSelection(selection);
    }

    private void ApplyStartupSelection(StartupSelection local)
    {
        if (SelectedInstance is not null) return;
        var remembered = local.Build;
        if (local.Inventory is { } inventory)
            _modFileCounts[remembered.Id] = inventory.Mods.Count;

        ApplyBuildFilter();
        // Keep the selection and its inventory in one dispatcher turn. A later
        // selection or manual refresh always reads the current directory.
        _deferModRefresh = true;
        try
        {
            SelectedInstance = remembered;
        }
        finally
        {
            _deferModRefresh = false;
        }

        if (local.ScanError is { } error)
        {
            // An immediate synchronous retry would block the same slow drive again.
            _modsListedFor = remembered;
            Status = Localize("Error_ReadMods", "Failed to read mods: {0}", error.Message);
            AppendConsole($"[startup] mods: {error.Message}");
        }
        else
        {
            RefreshModList(PackRefresh.Background, local.Inventory);
        }
    }

    // Yield to input and rendering even when all cached tasks complete synchronously.
    private static DispatcherOperation YieldToFrame() =>
        Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
}
