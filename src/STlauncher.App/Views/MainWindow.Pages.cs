using System;
using System.Collections.Generic;
using Avalonia.Controls;
using STlauncher.App.Controls;
using STlauncher.App.ViewModels;
using STlauncher.App.Views.Pages;

namespace STlauncher.App.Views;

public partial class MainWindow
{
    private readonly Dictionary<ShellSection, UserControl> _pages = new();
    private ShellSection _shown = ShellSection.Game;

    // Keep visited pages attached: their scroll positions, filters, flyouts and
    // editor state belong to this window. Unvisited pages cost no UI or bindings.
    private void ShowSection(ShellSection section)
    {
        if (_shown == section) return;

        if (!_pages.TryGetValue(section, out var page))
        {
            page = section switch
            {
                ShellSection.Builds => new BuildsPage(),
                ShellSection.Mods => new ModsPage(),
                ShellSection.Host => new HostPage(),
                ShellSection.Server => new ServerPage(),
                ShellSection.Console => new ConsolePage(),
                ShellSection.Skins => new SkinsPage(),
                ShellSection.Settings => new SettingsPage(),
                _ => throw new ArgumentOutOfRangeException(nameof(section))
            };

            page.IsVisible = false;
            Reveal.SetOnVisible(page, true);
            _pages.Add(section, page);
            PageDeck.Children.Add(page);
        }

        _pages[_shown].IsVisible = false;
        _shown = section;
        page.IsVisible = true;
    }
}
