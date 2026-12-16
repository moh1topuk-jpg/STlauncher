using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using STlauncher.Core;
using STlauncher.Core.Skins;

namespace STlauncher.App.Services;

/// <summary>Where to look for a skin. Auto tries them all in the launcher's order.</summary>
/// <summary>A skin from the public feed: the texture's hash, the PNG to keep and the figure to show.</summary>
public sealed record RandomSkin(string Id, byte[] Png, PlayerSkin Skin);

/// <param name="Next">The cursor for the page after this one, or null when the feed ended.</param>
public sealed record RandomSkinPage(IReadOnlyList<RandomSkin> Skins, string? Next);

public enum SkinSource
{
    Auto,
    Mojang,
    TLauncher,
    ElyBy,

    /// <summary>A file from the player's own library, whatever the name is.</summary>
    Library
}

/// <summary>
/// Fetches player skins as full textures, which both the face avatar and the 3D viewer
/// are drawn from.
/// </summary>
/// <remarks>Keep the priority of explicit skin systems. In Auto, slow requests
/// overlap with the next provider. Mirrors never populate the persistent cache.</remarks>
public sealed class SkinService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    /// <summary>A cached texture younger than this is not re-fetched.</summary>
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, (PlayerSkin Skin, DateTime Until)> _memory = new(StringComparer.OrdinalIgnoreCase);
    private PlayerSkin? _default;
    private PlayerSkin? _worn;
    private string? _wornId;

    public SkinService(HttpClient http, LauncherPaths paths, InGameSkin inGame)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _cacheDirectory = Path.Combine((paths ?? throw new ArgumentNullException(nameof(paths))).Meta, "skins");
        Library = new SkinLibrary(Path.Combine(paths.Root, "skins"));
        InGame = inGame ?? throw new ArgumentNullException(nameof(inGame));
    }

    /// <summary>"Show my skin in the game" for a build: the worn skin handed to the CustomSkinLoader mod.</summary>
    public InGameSkin InGame { get; }

    /// <summary>What <see cref="PlayerSkin.Source"/> says for a skin taken from the library.</summary>
    public const string LibrarySource = "library";

    /// <summary>The player's own skins on disk. Not a cache: these are theirs.</summary>
    public SkinLibrary Library { get; }

    /// <summary>
    /// The library skin the figure wears, decoded once and kept until the library says
    /// it changed. Null when none is worn or its file cannot be read.
    /// </summary>
    public PlayerSkin? WornLibrarySkin
    {
        get
        {
            var entry = Library.Worn;

            if (entry is null)
            {
                return null;
            }

            if (_worn is not null && _wornId == entry.Id)
            {
                return _worn;
            }

            _worn = LoadLibrarySkin(entry);
            _wornId = _worn is null ? null : entry.Id;
            return _worn;
        }
    }

    /// <summary>Call after the worn skin was edited, so the next look reads the file again.</summary>
    public void ForgetWornLibrarySkin()
    {
        _worn = null;
        _wornId = null;
    }

    /// <summary>A library entry as a texture the figure can wear, or null when the file is unreadable.</summary>
    public PlayerSkin? LoadLibrarySkin(SkinEntry entry)
    {
        try
        {
            using var stream = File.OpenRead(Library.PathOf(entry.Id));
            var bitmap = new Bitmap(stream);

            return bitmap.PixelSize is { Width: 64, Height: 64 }
                ? new PlayerSkin(bitmap, isDefault: false, entry.SkinModel == SkinModel.Slim) { Source = LibrarySource }
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The built-in Steve, used when a name has no skin anywhere.</summary>
    public PlayerSkin Default
    {
        get
        {
            if (_default is null)
            {
                using var stream = AssetLoader.Open(new Uri("avares://STlauncher.App/Assets/steve.png"));
                _default = new PlayerSkin(new Bitmap(stream), isDefault: true);
            }

            return _default;
        }
    }

    /// <param name="source">
    /// One system to ask, or Auto for the launcher's own order. A player with a skin in
    /// several systems picks which one the launcher shows.
    /// </param>
    public async Task<PlayerSkin> GetSkinAsync(string username, SkinSource source = SkinSource.Auto, CancellationToken cancellationToken = default, bool refresh = false)
    {
        // A skin from the library is worn whatever the name is, and asks nobody.
        if (source == SkinSource.Library)
        {
            return WornLibrarySkin ?? Default;
        }

        username = username?.Trim() ?? string.Empty;
        if (!STlauncher.Core.Auth.OfflineAuth.IsValidUsername(username)) return Default;
        cancellationToken.ThrowIfCancellationRequested();
        var key = Key(username, source);
        var cachePath = Path.Combine(_cacheDirectory, SafeFileName(key) + ".png");
        if (!refresh && (TryFresh(username, source) ?? ReadFresh(key, cachePath)) is { } cached)
            return cached;

        var fetched = await FetchAsync(username, source, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (fetched is { } found && TryDecode(found.Bytes, found.Slim, found.Source) is { } skin)
        {
            if (IsTrustedSource(found.Source))
            {
                SaveCached(cachePath, found.Bytes, found.Slim, found.Source);
            }

            return IsTrustedSource(found.Source) ? Remember(key, skin, DateTime.UtcNow) : skin;
        }

        // Nothing reachable: the last skin we saw for this name beats a stranger's face.
        // Not remembered for the session, so the next look retries the network.
        if (LoadCached(cachePath, TimeSpan.MaxValue) is { } stale && IsTrustedSource(stale.Source))
        {
            return stale;
        }

        // Deliberately not remembered under the real name: a network blip must not pin
        // Steve to a player until the launcher restarts.
        return Default;
    }

    /// <summary>
    /// What is known about a name without asking anyone: the session's copy or the file on
    /// disk, however old. Null when the name has never been seen. Shown the moment the
    /// name changes, so the previous player's face does not linger while the network
    /// takes its time.
    /// </summary>
    public PlayerSkin? PeekCached(string username, SkinSource source = SkinSource.Auto)
    {
        if (source == SkinSource.Library) return WornLibrarySkin;
        username = username?.Trim() ?? string.Empty;
        if (!STlauncher.Core.Auth.OfflineAuth.IsValidUsername(username)) return null;
        var key = Key(username, source);
        if (_memory.TryGetValue(key, out var cached)) return cached.Skin;

        var path = Path.Combine(_cacheDirectory, SafeFileName(key) + ".png");
        if (LoadCached(path, TimeSpan.MaxValue) is not { } stored || !IsTrustedSource(stored.Source)) return null;
        return Remember(key, stored, File.GetLastWriteTimeUtc(path));
    }

    private static string Key(string username, SkinSource source) =>
        source == SkinSource.Auto ? username : $"{username}@{source}";

    public PlayerSkin? TryFresh(string username, SkinSource source) =>
        _memory.TryGetValue(Key(username, source), out var hit) && hit.Until > DateTime.UtcNow ? hit.Skin : null;

    private PlayerSkin? ReadFresh(string key, string path) =>
        LoadCached(path, CacheLifetime) is { } skin && IsTrustedSource(skin.Source)
            ? Remember(key, skin, File.GetLastWriteTimeUtc(path)) : null;

    private static bool IsTrustedSource(string? source)
        => source is "Mojang" or "TLauncher" or "ely.by";

    private PlayerSkin Remember(string key, PlayerSkin skin, DateTime savedAt)
    {
        if (_memory.Count >= 32)
            _memory.TryRemove(_memory.MinBy(pair => pair.Value.Until).Key, out _);
        _memory[key] = (skin, savedAt + CacheLifetime);
        return skin;
    }

    /// <summary>A texture as fetched, with the model type when the source stated it, and who served it.</summary>
    private readonly record struct Fetched(byte[] Bytes, bool? Slim, string Source);

    /// <summary>
    /// The sources in order, and why in that order.
    ///
    /// Most players of an offline server have no Mojang account; their skin lives where
    /// they set it - TLauncher's or ely.by's skin system - and both answer by nickname.
    /// Mojang goes first because it states the model type and is what the mirrors copy.
    /// The mirrors (minotar, mc-heads) only ever have Mojang skins, so they are asked
    /// only when Mojang could not be reached, never when Mojang said the name does not
    /// exist. That last case is what used to go wrong: mc-heads answers any unknown name
    /// with a 200 and a Steve, which the launcher took for the player's skin and cached.
    /// </summary>
    private async Task<Fetched?> FetchAsync(string username, SkinSource source, CancellationToken cancellationToken)
    {
        var name = Uri.EscapeDataString(username);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var token = budget.Token;
        Task<Fetched?> TLauncher(CancellationToken ct) => FetchFromTextureJsonAsync(
            $"https://auth.tlauncher.org/skin/profile/texture/login/{name}", "TLauncher", ct);
        Task<Fetched?> Ely(CancellationToken ct) => FetchFromTextureJsonAsync(
            $"http://skinsystem.ely.by/textures/{name}", "ely.by", ct);

        try
        {
            if (source == SkinSource.Mojang) return (await FetchFromMojangAsync(name, token).ConfigureAwait(false)).Skin;
            if (source == SkinSource.TLauncher) return await TLauncher(token).ConfigureAwait(false);
            if (source == SkinSource.ElyBy) return await Ely(token).ConfigureAwait(false);

            // Give each authority a head start. A quick hit avoids sending the name
            // elsewhere. A stalled authority cannot consume every later provider's time.
            var official = TimedMojangAsync(name, token);
            await Task.WhenAny(official, Task.Delay(300, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (official.IsCompletedSuccessfully && official.Result.Skin is { } early) return early;

            var tl = TimedSkinAsync(TLauncher, token);
            var ely = AfterTLauncherAsync();
            var (mojang, known) = await official.ConfigureAwait(false);
            if (mojang is not null) return mojang;
            if (await tl.ConfigureAwait(false) is { } second) return second;
            if (await ely.ConfigureAwait(false) is { } third) return third;
            if (known == false) return null;

            foreach (var mirror in new[] { "minotar.net", "mc-heads.net" })
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(850);
                try
                {
                    if (await GetBytesAsync($"https://{mirror}/skin/{name}", limit.Token).ConfigureAwait(false) is { } bytes)
                        return new Fetched(bytes, null, mirror.Split('.')[0]);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            return null;

            async Task<Fetched?> AfterTLauncherAsync()
            {
                await Task.WhenAny(tl, Task.Delay(300, token)).ConfigureAwait(false);
                if (token.IsCancellationRequested || (tl.IsCompletedSuccessfully && tl.Result is not null)) return null;
                return await TimedSkinAsync(Ely, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            budget.Cancel();
        }
    }

    private async Task<(Fetched? Skin, bool? Known)> TimedMojangAsync(string name, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(2200);
        try { return await FetchFromMojangAsync(name, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return (null, null); }
    }

    private static async Task<Fetched?> TimedSkinAsync(Func<CancellationToken, Task<Fetched?>> fetch, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(2200);
        try { return await fetch(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
    }

    private async Task<(Fetched? Skin, bool? Known)> FetchFromMojangAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            var (profile, status) = await GetJsonWithStatusAsync($"https://api.mojang.com/users/profiles/minecraft/{name}", cancellationToken).ConfigureAwait(false);

            using (profile)
            {
                if (status is 204 or 404)
                {
                    return (null, false);
                }

                if (profile is null || !profile.RootElement.TryGetProperty("id", out var idNode))
                {
                    return (null, null);
                }

                using var session = await GetJsonAsync(
                    $"https://sessionserver.mojang.com/session/minecraft/profile/{idNode.GetString()}",
                    cancellationToken).ConfigureAwait(false);

                if (session is null || !session.RootElement.TryGetProperty("properties", out var properties))
                {
                    return (null, true);
                }

                foreach (var property in properties.EnumerateArray())
                {
                    if (property.TryGetProperty("name", out var n) && n.GetString() == "textures" &&
                        property.TryGetProperty("value", out var v) && v.GetString() is { } encoded)
                    {
                        using var textures = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(encoded));

                        if (textures.RootElement.TryGetProperty("textures", out var t) && SkinFromJson(t, out var url, out var slim))
                        {
                            var bytes = await GetBytesAsync(url, cancellationToken).ConfigureAwait(false);
                            return (bytes is null ? null : new Fetched(bytes, slim, "Mojang"), true);
                        }
                    }
                }

                return (null, true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// TLauncher and ely.by publish the same shape: {"SKIN":{"url":…,"metadata":{"model":"slim"}}}.
    /// An unknown name is an empty object or a 404.
    /// </summary>
    private async Task<Fetched?> FetchFromTextureJsonAsync(string endpoint, string source, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await GetJsonAsync(endpoint, cancellationToken).ConfigureAwait(false);

            if (document is null || !SkinFromJson(document.RootElement, out var url, out var slim))
            {
                return null;
            }

            var bytes = await GetBytesAsync(url, cancellationToken).ConfigureAwait(false);
            return bytes is null ? null : new Fetched(bytes, slim, source);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads SKIN.url and SKIN.metadata.model from a textures object.</summary>
    private static bool SkinFromJson(System.Text.Json.JsonElement textures, out string url, out bool? slim)
    {
        url = string.Empty;
        slim = null;

        if (textures.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !textures.TryGetProperty("SKIN", out var skin) ||
            skin.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !skin.TryGetProperty("url", out var urlNode) ||
            urlNode.GetString() is not { Length: > 0 } skinUrl)
        {
            return false;
        }

        url = skinUrl;

        // {"metadata":{"model":"slim"}} marks the slim model; absent means classic.
        slim = skin.TryGetProperty("metadata", out var metadata) &&
               metadata.ValueKind == System.Text.Json.JsonValueKind.Object &&
               metadata.TryGetProperty("model", out var model) &&
               string.Equals(model.GetString(), "slim", StringComparison.OrdinalIgnoreCase);

        return true;
    }

    private async Task<System.Text.Json.JsonDocument?> GetJsonAsync(string url, CancellationToken cancellationToken)
        => (await GetJsonWithStatusAsync(url, cancellationToken).ConfigureAwait(false)).Document;

    private async Task<(System.Text.Json.JsonDocument? Document, int? Status)> GetJsonWithStatusAsync(string url, CancellationToken cancellationToken)
    {
        var (bytes, status) = await GetBytesWithStatusAsync(url, cancellationToken).ConfigureAwait(false);

        try
        {
            return (bytes is null ? null : System.Text.Json.JsonDocument.Parse(bytes), status);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, status);
        }
    }

    /// <summary>One request with its own short timeout; any failure is simply "not here".</summary>
    private async Task<byte[]?> GetBytesAsync(string url, CancellationToken cancellationToken)
    {
        var (bytes, _) = await GetBytesWithStatusAsync(url, cancellationToken).ConfigureAwait(false);
        return bytes is not null && SkinFile.IsPreviewTexture(bytes) ? bytes : null;
    }

    private async Task<(byte[]? Bytes, int? Status)> GetBytesWithStatusAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;

            if (!response.IsSuccessStatusCode)
            {
                return (null, status);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            return (bytes.Length > 0 ? bytes : null, status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller moved on (the name is being retyped); that is not a failure.
            throw;
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>The public list of skins recently uploaded to MineSkin, newest first.</summary>
    private const string RandomFeedUrl = "https://api.mineskin.org/v2/skins";

    /// <summary>Where Mojang serves a skin texture by its hash; the feed gives only the hash.</summary>
    private const string TextureUrl = "https://textures.minecraft.net/texture/";

    public const string RandomSource = "random";

    /// <summary>
    /// One page of the feed as skins that can be shown and kept. The feed is everything
    /// anyone uploads, so most of it is not a skin to wear: heads for server plugins with
    /// an empty body are left out, and so is whatever does not decode as a skin.
    /// </summary>
    /// <param name="after">The cursor of the previous page, or null for the newest.</param>
    public async Task<RandomSkinPage> GetRandomSkinsAsync(string? after, int want, CancellationToken cancellationToken = default)
    {
        var found = new List<RandomSkin>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursor = after;

        // A few feed pages at most: enough to fill the row even when half are heads.
        for (var round = 0; round < 3 && found.Count < want; round++)
        {
            var url = RandomFeedUrl + "?size=32" + (cursor is null ? string.Empty : "&after=" + Uri.EscapeDataString(cursor));
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                break;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;

            if (!root.TryGetProperty("skins", out var skins) || skins.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            var hashes = new List<string>();

            foreach (var skin in skins.EnumerateArray())
            {
                if (skin.TryGetProperty("texture", out var texture) && texture.GetString() is { Length: > 0 and <= 80 } hash &&
                    hash.All(Uri.IsHexDigit) && seen.Add(hash))
                {
                    hashes.Add(hash);
                }
            }

            var loaded = await Task.WhenAll(hashes.Select(hash => LoadRandomSkinAsync(hash, cancellationToken))).ConfigureAwait(false);
            found.AddRange(loaded.Where(skin => skin is not null).Select(skin => skin!));

            cursor = root.TryGetProperty("pagination", out var pagination) &&
                     pagination.TryGetProperty("next", out var next) &&
                     next.TryGetProperty("after", out var nextAfter)
                ? nextAfter.GetString()
                : null;

            if (cursor is null)
            {
                break;
            }
        }

        return new RandomSkinPage(found.Take(want).ToList(), cursor);
    }

    private async Task<RandomSkin?> LoadRandomSkinAsync(string hash, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await _http.GetByteArrayAsync(TextureUrl + hash, cancellationToken).ConfigureAwait(false);

            if (bytes.Length > 64 * 1024 || SkinPng.Decode(bytes) is not { } image || !IsWholeSkin(image))
            {
                return null;
            }

            // Saved as the editor would save it: a legacy 64x32 texture is already converted.
            var png = SkinPng.Encode(image);

            return TryDecode(png, null, RandomSource) is { } skin ? new RandomSkin(hash, png, skin) : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The front of the torso and of a leg are painted: a head for a plugin leaves them empty.</summary>
    private static bool IsWholeSkin(SkinImage image)
    {
        static int Painted(SkinImage image, int left, int top, int width, int height)
        {
            var count = 0;

            for (var y = top; y < top + height; y++)
            {
                for (var x = left; x < left + width; x++)
                {
                    if (image[x, y] >> 24 >= 128)
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        return Painted(image, 20, 20, 8, 12) >= 86 && Painted(image, 4, 20, 4, 12) >= 40;
    }

    private static PlayerSkin? TryDecode(byte[] bytes, bool? slim, string source)
    {
        try
        {
            if (!SkinFile.IsPreviewTexture(bytes)) return null;
            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);
            if (bitmap.PixelSize.Width > 64)
            {
                using var original = bitmap;
                var height = original.PixelSize.Height == original.PixelSize.Width ? 64 : 32;
                bitmap = original.CreateScaledBitmap(new Avalonia.PixelSize(64, height),
                    BitmapInterpolationMode.None);
            }

            // A skin is 64 wide; anything else is an error page or a placeholder image.
            if (bitmap.PixelSize.Width == 64 && bitmap.PixelSize.Height is 32 or 64)
                return new PlayerSkin(bitmap, isDefault: false, slim) { Source = source };
            bitmap.Dispose();
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The model type and the source are kept beside the texture in a small text file:
    /// "slim Mojang", "classic TLauncher", "? ely.by".
    /// </summary>
    private static string ModelPath(string texturePath) => Path.ChangeExtension(texturePath, ".model");

    private static PlayerSkin? LoadCached(string path, TimeSpan maxAge)
    {
        try
        {
            if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > maxAge)
            {
                return null;
            }

            bool? slim = null;
            var source = "cache";

            if (File.Exists(ModelPath(path)))
            {
                var parts = File.ReadAllText(ModelPath(path)).Trim().Split(' ', 2);
                slim = parts[0] switch { "slim" => true, "classic" => false, _ => null };
                source = parts.Length > 1 ? parts[1] : source;
            }

            return TryDecode(File.ReadAllBytes(path), slim, source);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void SaveCached(string path, byte[] bytes, bool? slim, string source)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            File.WriteAllBytes(path, bytes);
            File.WriteAllText(ModelPath(path), $"{(slim is { } known ? (known ? "slim" : "classic") : "?")} {source}");
        }
        catch (Exception)
        {
            // A cache that cannot be written is only a cache.
        }
    }

    private static string SafeFileName(string username)
    {
        var name = username.Trim();

        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        return name.ToLowerInvariant();
    }
}
