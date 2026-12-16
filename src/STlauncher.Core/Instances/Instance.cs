using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json.Serialization;
using STlauncher.Core.Loaders;

namespace STlauncher.Core.Instances;

public sealed class Instance : INotifyPropertyChanged
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("versionId")]
    public string? VersionId { get; set; }

    /// <summary>
    /// Id of a ready-made profile under <c>versions/</c> that starts this build - one
    /// imported from another launcher. When set the build launches by it as it is, and
    /// <see cref="VersionId"/> only says which Minecraft version it is, for the mod catalog.
    /// </summary>
    [JsonPropertyName("profileVersionId")]
    public string? ProfileVersionId { get; set; }

    [JsonPropertyName("loader")]
    public LoaderKind Loader { get; set; } = LoaderKind.Vanilla;

    [JsonPropertyName("loaderVersion")]
    public string? LoaderVersion { get; set; }

    [JsonPropertyName("maxMemoryMb")]
    public int MaxMemoryMb { get; set; } = 2048;

    [JsonPropertyName("minMemoryMb")]
    public int MinMemoryMb { get; set; } = 512;

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("javaPath")]
    public string? JavaPath { get; set; }

    /// <summary>
    /// Id of the catalog build this instance was created from. The launcher keeps such an
    /// instance in step with the catalog on every start; a build without this link is the
    /// player's own and is never touched.
    /// </summary>
    [JsonPropertyName("catalogBuildId")]
    public string? CatalogBuildId { get; set; }

    /// <summary>
    /// Game folder outside the launcher's own directory - a build imported from another
    /// launcher and left where it is. Null means the folder under <c>instances/</c>.
    /// The definition always stays with the launcher either way, so removing the build
    /// never touches somebody else's files.
    /// </summary>
    [JsonPropertyName("externalGameDirectory")]
    public string? ExternalGameDirectory { get; set; }

    /// <summary>Server pinned by the catalog build. Null means the launcher default.</summary>
    [JsonPropertyName("serverName")]
    public string? ServerName { get; set; }

    [JsonPropertyName("serverAddress")]
    public string? ServerAddress { get; set; }

    /// <summary>Extra arguments appended after the standard Minecraft arguments.</summary>
    [JsonPropertyName("extraGameArgs")]
    public string? ExtraGameArgs { get; set; }

    /// <summary>
    /// Extra JVM arguments, space-separated: garbage collector switches and the like,
    /// usually carried over from another launcher. Never trusted as stored - whoever
    /// starts the game passes them through <c>JvmArgumentAllowlist</c> first.
    /// </summary>
    [JsonPropertyName("extraJvmArgs")]
    public string? ExtraJvmArgs { get; set; }

    /// <summary>Catalog item ids that this build installs before every launch.</summary>
    [JsonPropertyName("enabledCatalogItems")]
    public List<string> EnabledCatalogItems { get; set; } = new();

    // A failed first installation must remain incomplete even if the next start is offline.
    [JsonPropertyName("requiredCatalogItems")]
    public List<string> RequiredCatalogItems { get; set; } = new();

    /// <summary>
    /// What was installed into this build and where it came from. The file on disk stays
    /// the source of truth; this list only adds names, descriptions and provenance.
    /// </summary>
    [JsonPropertyName("installedMods")]
    public List<InstalledModRecord> InstalledMods { get; set; } = new();

    /// <summary>
    /// "Show my skin in the game" for this build: off (null) until the player asks. See
    /// <see cref="STlauncher.Core.Skins.InGameSkin"/>.
    /// </summary>
    [JsonPropertyName("skinInGame")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public STlauncher.Core.Skins.InGameSkinSettings? SkinInGame { get; set; }

    /// <summary>
    /// What the "Ускорение" switch did to this build, so that switching it off undoes
    /// exactly that. Null until the switch is first used.
    /// </summary>
    [JsonPropertyName("boost")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public STlauncher.Core.Boost.BoostRecord? Boost { get; set; }

    /// <summary>
    /// What a performance preset changed in this build, so that it can be put back.
    /// Null when no preset was applied, or its changes were taken back.
    /// </summary>
    [JsonPropertyName("preset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public STlauncher.Core.Boost.PresetRecord? Preset { get; set; }

    /// <summary>
    /// The controls last carried over from another build, per key with the value before, so
    /// that "put it back" is possible. Null when none were, or they were put back.
    /// </summary>
    [JsonPropertyName("controlsTransfer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public STlauncher.Core.Launch.ControlsTransferRecord? ControlsTransfer { get; set; }

    /// <summary>
    /// Soft warnings of the pre-launch check the player put away, one per mod file. Each
    /// lapses when its file changes. Null until the first one.
    /// </summary>
    [JsonPropertyName("dismissedWarnings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<STlauncher.Core.Mods.DismissedBuildWarning>? DismissedWarnings { get; set; }

    /// <summary>When this build was last checked for mod updates, what was found, what was skipped.</summary>
    [JsonPropertyName("modUpdates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public STlauncher.Core.Mods.ModUpdateState? ModUpdates { get; set; }

    /// <summary>
    /// The catalog changes the player answered "not now" to (a fingerprint, see
    /// <see cref="STlauncher.Core.Mods.ModUpdatePolicy.CatalogOfferKey"/>). The same
    /// changes are not offered again; a new catalog revision is.
    /// </summary>
    [JsonPropertyName("declinedCatalogOffer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeclinedCatalogOffer { get; set; }

    /// <summary>
    /// The player put the build back as it was (<see cref="BuildStates"/>): the catalog's
    /// files are not fetched before a launch until the player takes the catalog's changes
    /// again. Without it, the next "Play" would quietly undo the restore.
    /// </summary>
    [JsonPropertyName("catalogHeld")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CatalogHeld { get; set; }

    /// <summary>Last time this build was launched, for sorting and display.</summary>
    [JsonPropertyName("lastPlayedAt")]
    public DateTimeOffset? LastPlayedAt { get; set; }

    /// <summary>Seconds played in this build, over all sessions ever, even those dropped from the list.</summary>
    [JsonPropertyName("playSeconds")]
    public long PlaySeconds { get; set; }

    /// <summary>The most recent sessions, newest last, for "this week".</summary>
    [JsonPropertyName("playSessions")]
    public List<PlaySession> PlaySessions { get; set; } = new();

    /// <summary>Where that time went: per server and in single-player, read from the game's output.</summary>
    [JsonPropertyName("playPlaces")]
    public List<PlayPlace> PlayPlaces { get; set; } = new();

    /// <summary>
    /// Mods in the build, switched off ones included: the files in its folder. The catalog
    /// list stands in only until the first install, when the folder is still empty. It used
    /// to win always, so a catalog build with the player's own mods on top showed the
    /// catalog's number in one place and the folder's in another. Not serialized.
    /// </summary>
    [JsonIgnore]
    public int ModCount => DetectedModCount > 0 ? DetectedModCount : EnabledCatalogItems.Count;

    /// <summary>
    /// Mod files found in the build's folder. Filled in by whoever can look at the disk;
    /// it is what an imported build has instead of a list from the catalog.
    /// </summary>
    [JsonIgnore]
    public int DetectedModCount
    {
        get => _detectedModCount;
        set
        {
            if (_detectedModCount == value) return;
            _detectedModCount = value;
            // Background counts update labels without recreating the entire list.
            PropertyChanged?.Invoke(this, new(nameof(DetectedModCount)));
            PropertyChanged?.Invoke(this, new(nameof(ModCount)));
        }
    }

    private int _detectedModCount;
    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}