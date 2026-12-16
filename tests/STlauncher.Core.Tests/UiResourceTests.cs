using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace STlauncher.Core.Tests;

/// <summary>
/// Guards the UI resources: every {DynamicResource} key used in XAML must exist, and both
/// language dictionaries must define the same keys. Missing keys render as empty text,
/// which is invisible in build output.
/// </summary>
public class UiResourceTests
{
    private static readonly Regex KeyRegex = new("x:Key=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex ResourceRegex = new(
        @"(?:DynamicResource|StaticResource)\s+([A-Za-z0-9_]+)",
        RegexOptions.Compiled);

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "STlauncher.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    [Fact]
    public void MainWindowStartsWithHomeOnlyAndCanReachEveryRailPage()
    {
        var views = Path.Combine(RepoRoot(), "src", "STlauncher.App", "Views");
        var window = XElement.Load(Path.Combine(views, "MainWindow.axaml"));
        var deck = window.Descendants().Single(x => (string?)x.Attribute("Name") == "PageDeck");
        Assert.Equal("GamePage", Assert.Single(deck.Elements()).Name.LocalName);

        var destinations = window.Descendants().Where(x => (string?)x.Attribute("Classes") == "rail").ToArray();
        Assert.NotEmpty(destinations);
        var routes = File.ReadAllText(Path.Combine(views, "MainWindow.Pages.cs"));
        foreach (var button in destinations)
        {
            Assert.NotNull(button.Attribute("AutomationProperties.Name"));
            var section = button.Attribute("CommandParameter")!.Value;
            if (section != "Game") Assert.Contains($"ShellSection.{section} => new {section}Page()", routes);
        }
    }

    [Fact]
    public void HomeSeparatesLaunchActionsAndHasOneNonInteractiveSnowLayer()
    {
        var app = Path.Combine(RepoRoot(), "src", "STlauncher.App");
        var home = XElement.Load(Path.Combine(app, "Views", "Pages", "GamePage.axaml"));
        var buttons = home.Descendants().Where(x => x.Name.LocalName == "Button");
        foreach (var command in new[] { "PlayCommand", "PlayOnServerCommand", "AddBuildFromCodeCommand" })
            Assert.Contains(buttons, x => (string?)x.Attribute("Command") == "{Binding " + command + "}");

        var fields = home.Descendants().Where(x => x.Name.LocalName == "EmberField").ToArray();
        var snow = Assert.Single(fields.Where(x => (string?)x.Attribute("Name") == "HomeSnow"));
        Assert.Equal("False", (string?)snow.Attribute("IsHitTestVisible"));
        Assert.Equal("Panel", snow.Parent!.Name.LocalName);
        foreach (var option in new[] { "IsWinterLook", "AnimatedBackground" })
            Assert.Contains(snow.Descendants(), el => (string?)el.Attribute("Path") == option);
        Assert.All(fields.Except(new[] { snow }), x =>
            Assert.Contains(x.Ancestors(), parent => (string?)parent.Attribute("Name") == "FigureSlot"));
    }

    [Fact]
    public void SeasonalLandscapeSharesTheLookAndDoesNotBlockTheLights()
    {
        var app = Path.Combine(RepoRoot(), "src", "STlauncher.App");
        var home = XElement.Load(Path.Combine(app, "Views", "Pages", "GamePage.axaml"));
        var image = home.Descendants().Single(x => (string?)x.Attribute("Name") == "Landscape");
        Assert.Equal("{Binding Artwork.Landscape^}", (string?)image.Attribute("Source"));
        Assert.Equal("{Binding IsWinterLook}", (string?)image.Attribute("Classes.winter"));
        Assert.Equal("False", (string?)image.Attribute("IsHitTestVisible"));
        Assert.Contains(image.ElementsAfterSelf(), x => (string?)x.Attribute("Name") == "WinterLights");
        foreach (var file in new[] { "home-dusk.png", "home-winter.png" })
            Assert.True(File.Exists(Path.Combine(app, "Assets", file)));
    }

    [Fact]
    public void WinterDecorationsFollowTheHomeSeasonAndLeaveControlsClickable()
    {
        var home = XElement.Load(Path.Combine(RepoRoot(), "src", "STlauncher.App", "Views", "Pages", "GamePage.axaml"));
        foreach (var name in new[] { "WinterTree", "WinterOrnaments", "WinterGifts", "ServerFrost", "FriendsFrost" })
        {
            var art = Assert.Single(home.Descendants().Where(x => (string?)x.Attribute("Name") == name));
            Assert.Equal("{Binding IsWinterLook}", (string?)art.Attribute("IsVisible"));
            Assert.Equal("False", (string?)art.Attribute("IsHitTestVisible"));
        }

        var stage = Assert.Single(home.Descendants().Where(x => (string?)x.Attribute("Name") == "Stage"));
        Assert.Equal("{Binding StageHeadDecoration}", (string?)stage.Attribute("HeadDecoration"));
        Assert.Equal("True", (string?)stage.Attribute("Animated"));
    }

    [Fact]
    public void HomeGarlandsReceiveInputAndRespectTheSeasonAndMotionSettings()
    {
        var home = XElement.Load(Path.Combine(RepoRoot(), "src", "STlauncher.App", "Views", "Pages", "GamePage.axaml"));
        var strings = home.Descendants().Where(x => x.Name.LocalName == "WinterGarland").ToArray();
        Assert.Equal(2, strings.Length);
        foreach (var lights in strings)
        {
            Assert.Equal("{Binding IsWinterLook}", (string?)lights.Attribute("IsVisible"));
            Assert.Equal("{Binding AnimatedBackground}", (string?)lights.Attribute("MotionEnabled"));
            Assert.DoesNotContain(lights.AncestorsAndSelf(), x => (string?)x.Attribute("IsHitTestVisible") == "False");
            Assert.NotNull(lights.Attribute("AutomationProperties.Name"));
        }
    }

    [Fact]
    public void LauncherScreensShareSeasonalArtworkAndBothServerBadgesUseTheSameSource()
    {
        var views = Path.Combine(RepoRoot(), "src", "STlauncher.App", "Views");
        XElement Page(string name) => XElement.Load(Path.Combine(views, name + ".axaml"));
        void Uses(string page, string binding) => Assert.Contains(Page(page).Descendants(), element =>
            element.Name.LocalName == "Image" && (string?)element.Attribute("Source") == "{Binding " + binding + "}");

        Assert.Equal("{Binding Artwork.Icon}", (string?)Page("MainWindow").Attribute("Icon"));
        Uses("MainWindow", "Artwork.Logo");
        Uses("SplashOverlay", "Artwork.Logo");
        Uses("OnboardingOverlay", "Owner.Artwork.Logo");
        Uses("Pages/GamePage", "ServerBadge");
        Uses("Pages/ServerPage", "ServerBadge");
    }

    [Theory]
    [InlineData("app.ico")]
    [InlineData("app-standard.ico")]
    public void LauncherIconContainsTrayAndDesktopSizes(string name)
    {
        var data = File.ReadAllBytes(Path.Combine(RepoRoot(), "src", "STlauncher.App", "Assets", name));
        Assert.Equal(1, BitConverter.ToUInt16(data, 2));
        var entries = Enumerable.Range(0, BitConverter.ToUInt16(data, 4)).Select(i => 6 + i * 16).ToArray();
        foreach (var width in new byte[] { 16, 32, 48, 0 }) // zero encodes 256
            Assert.Contains(entries, i => data[i] == width && data[i + 1] == width);
        foreach (int entry in entries)
        {
            int start = BitConverter.ToInt32(data, entry + 12);
            int length = BitConverter.ToInt32(data, entry + 8);
            Assert.InRange(start, 6 + entries.Length * 16, data.Length - 1);
            Assert.InRange(length, 1, data.Length - start);
        }
    }

    private static XElement SettingsPage() => XElement.Load(
        Path.Combine(RepoRoot(), "src", "STlauncher.App", "Views", "Pages", "SettingsPage.axaml"));

    [Fact]
    public void EachSettingsSectionHasOneNavigationTargetAndAHeading()
    {
        var page = SettingsPage();
        var index = page.Descendants().Single(x => (string?)x.Attribute("Name") == "IndexPanel");
        var groups = page.Descendants().Single(x => (string?)x.Attribute("Name") == "SearchRoot");
        var targets = index.Elements().Select(x => (string?)x.Attribute("Tag")).ToArray();
        Assert.NotEmpty(targets);
        Assert.Equal(targets.Length, targets.Distinct().Count());
        Assert.Equal(targets, groups.Elements().Select(x => (string?)x.Attribute("Name")).ToArray());
        Assert.All(groups.Elements(), group => Assert.Single(group.Elements()
            .Where(x => x.Attributes().Any(a => a.Name.LocalName == "SettingsSearch.Heading"))));
    }

    [Fact]
    public void SettingsPaletteEntriesOpenTheSectionAdvertisedByTheMenu()
    {
        var page = SettingsPage();
        var buttons = page.Descendants().Single(x => (string?)x.Attribute("Name") == "IndexPanel").Elements();
        var groups = page.Descendants().Single(x => (string?)x.Attribute("Name") == "SearchRoot")
            .Elements().ToDictionary(x => x.Attribute("Name")!.Value);
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "STlauncher.App", "Controls", "SettingsSearchIndex.cs"));
        var entries = Regex.Matches(source, @"new\(""(\w+)"",\s*""(\w+)""");
        Assert.NotEmpty(entries);
        foreach (Match entry in entries)
        {
            var title = "{DynamicResource " + entry.Groups[1].Value + "}";
            var menu = "{DynamicResource " + entry.Groups[2].Value + "}";
            var button = buttons.Single(b => b.Descendants().Any(x => (string?)x.Attribute("Text") == menu));
            var group = groups[button.Attribute("Tag")!.Value];
            Assert.Contains(group.Descendants(), element =>
                (string?)element.Attribute("Text") == title || (string?)element.Attribute("Content") == title);
        }
    }

    [Fact]
    public void SettingsSwitchesHaveAccessibleLabels()
    {
        var switches = SettingsPage().Descendants().Where(x => x.Name.LocalName == "ToggleSwitch");
        Assert.NotEmpty(switches);
        Assert.All(switches, control =>
            Assert.False(string.IsNullOrWhiteSpace((string?)control.Attribute("AutomationProperties.Name"))));
    }

    [Theory]
    [InlineData("GamePage")]
    [InlineData("ServerPage")]
    public void ServerIndicatorsDistinguishPendingFromOffline(string page)
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "STlauncher.App", "Views", "Pages", page + ".axaml"));
        Assert.Contains("{Binding IsServerPending}", text);
        Assert.Contains("{Binding IsServerOffline}", text);
        Assert.Contains("{Binding HasRecentCount}", text);
        Assert.Contains("{Binding RefreshServerStatusCommand}", text);
        Assert.DoesNotContain("{Binding !IsServerOnline}", text);
        if (page == "ServerPage") Assert.Contains("{DynamicResource Server_CheckingOnline}", text);
    }

    private static Dictionary<string, HashSet<string>> ReadKeys(string path)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var text = File.ReadAllText(path);

        foreach (Match match in KeyRegex.Matches(text))
        {
            var key = match.Groups[1].Value;

            if (!result.TryGetValue(key, out var files))
            {
                files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[key] = files;
            }

            files.Add(Path.GetFileName(path));
        }

        return result;
    }

    /// <summary>
    /// A key defined twice makes Avalonia throw while loading the dictionary, so the whole
    /// language fails: switching to English once showed a stack trace where the settings
    /// should have been. The key count of each file has to match the distinct count.
    /// </summary>
    [Theory]
    [InlineData("ru.axaml")]
    [InlineData("en.axaml")]
    public void LanguageDictionary_DefinesEachKeyOnce(string file)
    {
        var path = Path.Combine(RepoRoot(), "src", "STlauncher.App", "Assets", "Lang", file);

        var keys = KeyRegex.Matches(File.ReadAllText(path)).Select(m => m.Groups[1].Value).ToList();
        var duplicates = keys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();

        Assert.True(duplicates.Count == 0, $"Defined more than once in {file}: " + string.Join(", ", duplicates));
    }

    [Fact]
    public void LanguageDictionaries_DefineTheSameKeys()
    {
        var root = RepoRoot();
        var langDir = Path.Combine(root, "src", "STlauncher.App", "Assets", "Lang");

        var ru = ReadKeys(Path.Combine(langDir, "ru.axaml"));
        var en = ReadKeys(Path.Combine(langDir, "en.axaml"));

        var missingInEn = ru.Keys.Except(en.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();
        var missingInRu = en.Keys.Except(ru.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();

        Assert.True(missingInEn.Count == 0, "Missing in en.axaml: " + string.Join(", ", missingInEn));
        Assert.True(missingInRu.Count == 0, "Missing in ru.axaml: " + string.Join(", ", missingInRu));
    }

    [Fact]
    public void EveryResourceUsedInXaml_IsDefined()
    {
        var root = RepoRoot();
        var appDir = Path.Combine(root, "src", "STlauncher.App");

        var defined = new HashSet<string>(StringComparer.Ordinal);

        foreach (var dictionary in new[]
                 {
                     Path.Combine(appDir, "Styles", "Colors.axaml"),
                     Path.Combine(appDir, "Styles", "Fluent.axaml"),
                Path.Combine(appDir, "Styles", "Icons.axaml"),
                     Path.Combine(appDir, "Assets", "Lang", "ru.axaml"),
                     Path.Combine(appDir, "Assets", "Lang", "en.axaml")
                 })
        {
            foreach (var key in ReadKeys(dictionary).Keys)
            {
                defined.Add(key);
            }
        }

        var used = new SortedSet<string>(StringComparer.Ordinal);
        var sources = new List<string>();

        foreach (var file in Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            sources.Add(file);

            // A page may keep templates of its own in its Resources. Those count for that
            // page alone: a key defined in one file and asked for in another is still missing.
            var own = KeyRegex.Matches(text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

            foreach (Match match in ResourceRegex.Matches(text))
            {
                if (!own.Contains(match.Groups[1].Value))
                {
                    used.Add(match.Groups[1].Value);
                }
            }
        }

        Assert.NotEmpty(sources);

        // Theme-derived keys provided by FluentTheme are resolved at runtime; keep the
        // allow-list explicit so a genuinely missing key still fails.
        var externallyProvided = new HashSet<string>(StringComparer.Ordinal)
        {
            "SystemControlForegroundBaseHighBrush",
            "SystemControlBackgroundChromeMediumLowBrush"
        };

        var missing = used
            .Where(key => !defined.Contains(key) && !externallyProvided.Contains(key))
            .ToList();

        Assert.True(missing.Count == 0, "Undefined resource keys: " + string.Join(", ", missing));
    }

    [Fact]
    public void LocalizeCalls_UseExistingKeys()
    {
        var root = RepoRoot();
        var appDir = Path.Combine(root, "src", "STlauncher.App");
        var langDir = Path.Combine(appDir, "Assets", "Lang");

        var defined = ReadKeys(Path.Combine(langDir, "ru.axaml")).Keys.ToHashSet(StringComparer.Ordinal);
        var callRegex = new Regex(@"Localize\(\s*""([^""]+)""", RegexOptions.Compiled);

        var missing = new List<string>();

        foreach (var file in Directory.EnumerateFiles(appDir, "*.cs", SearchOption.AllDirectories))
        {
            foreach (Match match in callRegex.Matches(File.ReadAllText(file)))
            {
                var key = match.Groups[1].Value;

                if (!defined.Contains(key))
                {
                    missing.Add($"{key} ({Path.GetFileName(file)})");
                }
            }
        }

        Assert.True(missing.Count == 0, "Unknown localization keys: " + string.Join(", ", missing));
    }
}