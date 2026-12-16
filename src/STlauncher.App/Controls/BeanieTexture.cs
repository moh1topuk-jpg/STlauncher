using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using STlauncher.App.Services;

namespace STlauncher.App.Controls;

/// <summary>Shared pixel atlas for the home stage's winter cap. No files or per-frame painting.</summary>
internal static class BeanieTexture
{
    private const int Width = 40;
    private const int Height = 51;
    private const int Scale = PlayerSkin.EnlargeFactor;

    private static Bitmap? _bitmap;

    private const uint Snow = 0xFFFFF9EF;
    private const uint Rib = 0xFFEAE6EC;
    private const uint Shadow = 0xFFCECADA;
    private const uint Red = 0xFFDE2341;
    private const uint Berry = 0xFFB51134;
    private const uint Highlight = 0xFFFF4751;

    public static Bitmap Get() => _bitmap ??= Paint();

    private static Bitmap Paint()
    {
        var pixels = new uint[Width * Height];

        // Cuff, stepped crown, folded tip and pompom. Each band starts with the two
        // horizontal faces, then one continuous strip around the four sides.
        Fill(pixels, 0, 0, 40, 10, (_, _) => Snow);
        Fill(pixels, 0, 10, 40, 2, (x, y) => (x % 2, y) switch
        {
            (0, 0) => Snow,
            (1, 1) => Shadow,
            _ => Rib
        });
        Fill(pixels, 0, 12, 36, 33, (x, y) => ((x + y * 3) % 7) switch
        {
            0 or 3 => Highlight,
            5 => Berry,
            _ => Red
        });
        Fill(pixels, 0, 21, 36, 2, (x, y) => (x % 9, y) switch
        {
            (4, 0) or (3 or 5, 1) => Snow,
            (4, 1) => 0xFFFFBE45,
            (0 or 8, _) or (2 or 6, 0) => Berry,
            _ => Red
        });
        Fill(pixels, 0, 45, 12, 6, (x, y) => y == 5 ? Rib : (x + 2 * y) % 4 == 0 ? Rib : Snow);

        var bitmap = new WriteableBitmap(
            new PixelSize(Width * Scale, Height * Scale), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

        using (var buffer = bitmap.Lock())
        {
            var row = new int[Width * Scale];

            for (var y = 0; y < Height * Scale; y++)
            {
                for (var x = 0; x < Width * Scale; x++)
                {
                    row[x] = unchecked((int)pixels[y / Scale * Width + x / Scale]);
                }

                Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, row.Length);
            }
        }

        return bitmap;
    }

    private static void Fill(uint[] pixels, int left, int top, int width, int height, Func<int, int, uint> texel)
    {
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[(top + y) * Width + left + x] = texel(x, y);
            }
        }
    }
}
