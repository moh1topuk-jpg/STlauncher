using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STlauncher.App.ViewModels;

namespace STlauncher.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        _pages.Add(ShellSection.Game, HomePage);
        FitToScreen();
        SizeChanged += (_, _) => UpdateCompactScale();
        DataContextChanged += (_, _) => WatchShell();
        InitializeSearch();

        // Keep layout and bindings warm, but skip compositing and animating the
        // covered page. Resume at the flash, before the overlay starts fading.
        Splash.AttachedToVisualTree += (_, _) => ShellContent.Opacity = Splash.IsVisible ? 0 : 1;
        Splash.Releasing += (_, _) => ShellContent.Opacity = 1;
        Splash.DetachedFromVisualTree += (_, _) => ShellContent.Opacity = 1;
        // The mark flies to the rail logo, wherever the layout puts it.
        Splash.LayoutUpdated += AlignSplash;
    }

    internal bool IsCoveredBySplash => ShellContent.Opacity == 0;

    private void AlignSplash(object? sender, EventArgs e)
    {
        if (!Splash.IsVisible)
        {
            ShellContent.Opacity = 1;
            Splash.LayoutUpdated -= AlignSplash;
            return;
        }

        if (RailLogo.Bounds.Width > 0 &&
            Avalonia.VisualExtensions.TranslatePoint(RailLogo, new Avalonia.Point(RailLogo.Bounds.Width / 2, RailLogo.Bounds.Height / 2), Splash) is { X: > 0, Y: > 0 } centre)
        {
            Splash.RailLogoCentre = centre;
        }
    }

    private void FitToScreen()
    {
        try
        {
            if (Screens.Primary is not { } screen)
            {
                return;
            }

            var area = screen.WorkingArea;
            var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
            var maxWidth = area.Width / scaling - 24;
            var maxHeight = area.Height / scaling - 24;

            Width = Math.Max(MinWidth, Math.Min(Width, maxWidth));
            Height = Math.Max(MinHeight, Math.Min(Height, maxHeight));
        }
        catch (Exception)
        {
            // No screen information: the default size stands.
        }
    }

    private MainWindowViewModel? _shell;

    /// <summary>The player's scale lives in the view model; the window applies it as it changes.</summary>
    private void WatchShell()
    {
        if (_shell is not null)
        {
            _shell.PropertyChanged -= OnShellChanged;
        }

        _shell = DataContext as MainWindowViewModel;

        if (_shell is not null)
        {
            _shell.PropertyChanged += OnShellChanged;
            ShowSection(_shell.Section);
        }

        UpdateCompactScale();
    }

    private void OnShellChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.Section) && _shell is not null)
        {
            ShowSection(_shell.Section);
        }
        else if (e.PropertyName == nameof(MainWindowViewModel.UiScale))
        {
            UpdateCompactScale();
        }
    }

    /// <summary>
    /// Below a comfortable height the interface shrinks as a whole, never by clipping. The
    /// player's own scale comes on top, measured against the room it leaves: 125 % on a
    /// small window would push the edges out of sight, so the compact rule wins there.
    /// </summary>
    private void UpdateCompactScale()
    {
        var user = _shell?.UiScale ?? 1.0;
        var height = ClientSize.Height / user;
        var width = ClientSize.Width / user;
        var compact = height < 620 || width < 980 ? 0.86
            : height < 700 || width < 1080 ? 0.93
            : 1.0;
        // Respect zoom up to the point where buttons start covering other controls.
        var scale = compact * user;
        if (ClientSize is { Width: > 0, Height: > 0 })
        {
            scale = Math.Min(scale, Math.Min(ClientSize.Width / 960, ClientSize.Height / 600));
            RailSections.Classes.Set("compact", ClientSize.Height / scale < 680);
        }

        var current = Zoom.LayoutTransform is Avalonia.Media.ScaleTransform existing ? existing.ScaleX : 1.0;

        if (Math.Abs(current - scale) < 0.001)
        {
            return;
        }

        Zoom.LayoutTransform = Math.Abs(scale - 1.0) < 0.001 ? null : new Avalonia.Media.ScaleTransform(scale, scale);
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        BeginMoveDrag(e);
    }

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
