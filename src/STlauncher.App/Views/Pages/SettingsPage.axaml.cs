using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STlauncher.App.Controls;

namespace STlauncher.App.Views.Pages;

public partial class SettingsPage : UserControl
{
    private string _selected = nameof(GameSection);

    public SettingsPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => IndexPanel.Classes.Set("compact", e.NewSize.Height < 540);
        DevTab.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty) ShowSettings();
        };
        ShowSettings();
    }

    private void OnIndexClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        _selected = name;
        if (string.IsNullOrEmpty(SearchBox.Text)) ShowSettings();
        else SearchBox.Clear();
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e) => ShowSettings();

    private void OnClearSearch(object? sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text is { Length: > 0 })
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!e.Handled && e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void ShowSettings()
    {
        if (!DevTab.IsVisible && _selected == nameof(DevSection))
            _selected = nameof(DiagnosticsSection);

        // Restore the allowed sections before filtering. Search uses temporary visibility
        // overrides and never changes the last section the player actually selected.
        if (!string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            foreach (var section in SearchRoot.Children)
                section.IsVisible = section != DevSection || DevTab.IsVisible;
        }

        var matches = SettingsSearch.Filter(SearchRoot, SearchBox.Text);
        var searching = matches >= 0;
        if (!searching)
        {
            foreach (var section in SearchRoot.Children)
                section.IsVisible = section.Name == _selected;
        }

        foreach (var button in IndexPanel.Children.OfType<Button>())
            button.Classes.Set("active", !searching && button.Tag as string == _selected);

        if (BackupsSection.IsVisible && DataContext is ViewModels.MainWindowViewModel owner)
            owner.EnsureBackupsLoaded();

        SearchEmpty.IsVisible = matches == 0;
        ClearSearch.IsVisible = SearchBox.Text is { Length: > 0 };
        SettingsScroll.ScrollToHome();
    }

    /// <summary>"As in the game" or the player's own size: the two boxes appear with the second.</summary>
    private void OnResolutionModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode } && DataContext is ViewModels.MainWindowViewModel viewModel)
        {
            viewModel.UseDefaultResolution = mode == "default";
        }
    }
}
