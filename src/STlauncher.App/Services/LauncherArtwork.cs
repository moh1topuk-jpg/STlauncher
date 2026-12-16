using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace STlauncher.App.Services;

/// <summary>One set of local brand assets per look, shared by the splash, shell and server cards.</summary>
public sealed class LauncherArtwork
{
    private static readonly Lazy<LauncherArtwork> Winter = new(() => new("app.png", "app.ico", "home-winter.png", landscapeWidth: 600));
    private static readonly Lazy<LauncherArtwork> Standard = new(() => new("server-logo.png", "app-standard.ico", "home-dusk.png"));

    public static LauncherArtwork For(bool winter) => winter ? Winter.Value : Standard.Value;

    public Bitmap Logo { get; }
    public WindowIcon Icon { get; }

    // The large winter illustration decodes off the UI thread, once per look.
    private readonly Lazy<Task<Bitmap>> _landscape;
    public Task<Bitmap> Landscape => _landscape.Value;

    private LauncherArtwork(string logo, string icon, string landscape, int? landscapeWidth = null)
    {
        _landscape = new(() => Task.Run(() =>
        {
            using var scene = AssetLoader.Open(new Uri($"avares://STlauncher.App/Assets/{landscape}"));
            return landscapeWidth is int width ? Bitmap.DecodeToWidth(scene, width) : new Bitmap(scene);
        }));

        using var image = AssetLoader.Open(new Uri($"avares://STlauncher.App/Assets/{logo}"));
        Logo = Bitmap.DecodeToWidth(image, 256);
        using var stream = AssetLoader.Open(new Uri($"avares://STlauncher.App/Assets/{icon}"));
        Icon = new WindowIcon(stream);
    }
}
