using System.Text.Json;
using FocusRgb.Contracts;

namespace FocusRgb.Plugin.Steam.Tests
{
    public sealed class SteamLibrarySettingsTests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "focusrgb-steam-settings-" + Guid.NewGuid().ToString("N"));

        [Fact]
        public async Task Plugin_ExposesDetectedDefaultsWithoutWritingSavedSettings()
        {
            var root = Library("Detected", "570", "Example");
            var data = Path.Combine(_directory, "data");
            using var plugin = new SteamPlugin(new FixedLocator(root), dataDirectory: data);
            await plugin.GetStatusAsync(TestContext.Current.CancellationToken);
            using var defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "defaults.json")));
            Assert.Equal(root, defaults.RootElement.GetProperty("steamRoot").GetString());
            Assert.Equal(root, Assert.Single(defaults.RootElement.GetProperty("extraLibraryFolders").EnumerateArray()).GetString());
            Assert.Equal(root, defaults.RootElement.GetProperty("steamStatus").GetString());
            Assert.Equal("Not scanned yet", defaults.RootElement.GetProperty("libraryCount").GetString());
            Assert.Equal("Not scanned yet", defaults.RootElement.GetProperty("gameCount").GetString());
            Assert.False(File.Exists(Path.Combine(data, "settings.json")));
            Assert.Empty(Directory.GetFiles(data, "*.tmp"));
        }

        [Fact]
        public async Task DetectedDefaults_PreserveExplicitValuesAndFailNonFatally()
        {
            var root = Library("Detected", "570", "Example");
            var path = Path.Combine(_directory, "settings.json");
            const string original = "{\"steamRoot\":\"\",\"extraLibraryFolders\":[]}";
            File.WriteAllText(path, original);
            using var plugin = new SteamPlugin(new FixedLocator(root), dataDirectory: _directory);
            await plugin.GetStatusAsync(TestContext.Current.CancellationToken);
            Assert.Equal(original, File.ReadAllText(path));
            new SteamLibrarySettings.DefaultsWriter(path).WriteDetectedDefaults(root);
            Assert.Equal(original, File.ReadAllText(path));
        }

        [Fact]
        public async Task Defaults_KeepCompleteCounts_WhenDetectionAndScansRace()
        {
            var root = Library("Detected", "1", "Example");
            var writer = new SteamLibrarySettings.DefaultsWriter(_directory);
            var token = TestContext.Current.CancellationToken;
            await Task.WhenAll(
                Task.Run(() => writer.WriteDetectedDefaults(root), token),
                Task.Run(() => writer.WriteCompletedScan(2, 7), token));
            writer.WriteDetectedDefaults(root);

            using var defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "defaults.json")));
            Assert.Equal("2", defaults.RootElement.GetProperty("libraryCount").GetString());
            Assert.Equal(root, defaults.RootElement.GetProperty("steamStatus").GetString());
            Assert.Equal("7", defaults.RootElement.GetProperty("gameCount").GetString());
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        }

        private sealed class FixedLocator(string root) : ISteamRootLocator
        {
            public string? FindSteamRoot() => root;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DetectedDefaults_IncludeDeduplicatedModernAndLegacyLibraries(bool modern)
        {
            var root = Library("Root", "1", "First");
            var extra = Library("Extra", "2", "Second");
            var path = JsonSerializer.Serialize(extra);
            var value = modern ? "{ \"path\" " + path + " }" : path;
            File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"),
                "\"libraryfolders\" { \"0\" " + value + " \"1\" " + value + " \"2\" \"relative\" }");
            new SteamLibrarySettings.DefaultsWriter(_directory).WriteDetectedDefaults(root);
            using var defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "defaults.json")));
            var folders = defaults.RootElement.GetProperty("extraLibraryFolders").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal(new[] { root, extra }, folders);
            File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
            {
                steamRoot = defaults.RootElement.GetProperty("steamRoot"),
                extraLibraryFolders = folders,
                hideUnavailableGames = false
            }));
            var settings = SteamLibrarySettings.Load(_directory);
            Assert.Null(settings.Error);
            Assert.Equal(root, settings.SteamRoot);
            Assert.Equal(new[] { root, extra }, settings.ExtraLibraryFolders);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DetectedDefaults_KeepRootWhenLibraryFileIsMalformedOrOversized(bool oversized)
        {
            var root = Library("Root", "1", "First");
            File.WriteAllText(Path.Combine(root, "steamapps", "libraryfolders.vdf"), oversized ? new string('x', 4 * 1024 * 1024 + 1) : "\"broken\" {");
            new SteamLibrarySettings.DefaultsWriter(_directory).WriteDetectedDefaults(root);
            using var defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "defaults.json")));
            Assert.Equal(root, Assert.Single(defaults.RootElement.GetProperty("extraLibraryFolders").EnumerateArray()).GetString());
        }

        [Fact]
        public void Load_EmptyDefaultsKeepAutomaticDetection()
        {
            var settings = SteamLibrarySettings.Load(_directory);
            Assert.Null(settings.Error);
            Assert.Null(settings.SteamRoot);
            Assert.Empty(settings.ExtraLibraryFolders);
        }

        [Fact]
        public async Task Plugin_ConfiguredRootAndExtraFoldersDiscoverGamesWithoutRegistry()
        {
            var primary = Library("Primary", "570", "First");
            var extra = Library("Extra", "730", "Second");
            Directory.CreateDirectory(_directory);
            File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
            {
                steamRoot = primary, extraLibraryFolders = new[] { primary, extra, extra.ToUpperInvariant() }
            }));
            File.WriteAllText(Path.Combine(primary, "steamapps", "libraryfolders.vdf"),
                "\"libraryfolders\" { \"1\" " + JsonSerializer.Serialize(extra + Path.DirectorySeparatorChar) + " }");
            var settings = SteamLibrarySettings.Load(_directory);
            Assert.Null(settings.Error);
            Assert.False(settings.HideUnavailableGames);
            Assert.Equal(2, settings.ExtraLibraryFolders.Count);
            using var plugin = new SteamPlugin(new ThrowingLocator(), dataDirectory: _directory);

            var catalog = await plugin.ListCatalogAsync(new CatalogListParameters { Kind = "game" }, TestContext.Current.CancellationToken);

            Assert.Equal(["570", "730"], catalog.Items.Select(item => item.ResourceId).Order());
            Assert.All(catalog.Items, item => Assert.True(item.Available));
            Assert.NotNull(catalog.RefreshedAt);
            using var defaults = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "defaults.json")));
            Assert.Equal("2", defaults.RootElement.GetProperty("libraryCount").GetString());
            Assert.Equal("2", defaults.RootElement.GetProperty("gameCount").GetString());
        }

        [Fact]
        public async Task Plugin_ExtraLibrariesWorkWhenAutomaticDetectionFindsNothing()
        {
            var extra = Library("Extra", "570", "Extra");
            File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
            {
                steamRoot = "", extraLibraryFolders = new[] { extra }
            }));
            using var plugin = new SteamPlugin(new EmptyLocator(), dataDirectory: _directory);

            var catalog = await plugin.ListCatalogAsync(new CatalogListParameters { Kind = "game" }, TestContext.Current.CancellationToken);

            Assert.Equal("570", Assert.Single(catalog.Items).ResourceId);
        }

        [Theory]
        [InlineData("""{"hideUnavailableGames":"true"}""")]
        [InlineData("""{"hideUnavailableGames":null}""")]
        [InlineData("""{"hideUnavailableGames":1}""")]
        [InlineData("""{"hideUnavailableGames":true,"hideUnavailableGames":false}""")]
        [InlineData("""{"gameCount":"1"}""")]
        [InlineData("{broken")]
        [InlineData("{\"steamRoot\":1}")]
        [InlineData("{\"steamRoot\":\"relative/path\"}")]
        [InlineData("{\"steamRoot\":\"//server/share\"}")]
        [InlineData("{\"extraLibraryFolders\":{}}")]
        [InlineData("{\"extraLibraryFolders\":[null]}")]
        [InlineData("{\"extraLibraryFolders\":[\"relative\"]}")]
        [InlineData("{\"unknown\":true}")]
        public async Task Plugin_InvalidSettingsDisableCatalogWithActionableReason(string json)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(Path.Combine(_directory, "settings.json"), json);
            Assert.NotNull(SteamLibrarySettings.Load(_directory).Error);
            using var plugin = new SteamPlugin(new ThrowingLocator(), dataDirectory: _directory);

            var status = await plugin.GetStatusAsync(TestContext.Current.CancellationToken);
            var catalog = await plugin.ListCatalogAsync(new CatalogListParameters { Kind = "game" }, TestContext.Current.CancellationToken);

            Assert.Equal("unavailable", status.Availability);
            Assert.Equal("capability-unsupported", status.Reason!.Code);
            Assert.Equal("unsupported", catalog.Support);
            Assert.NotEmpty(catalog.Reason!.Message);
        }

        [Fact]
        public void Load_RejectsTooManyLibrariesAndOversizedSettings()
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(Path.Combine(_directory, "settings.json"), JsonSerializer.Serialize(new
            {
                extraLibraryFolders = Enumerable.Repeat("relative", 65).ToArray()
            }));
            Assert.Contains("64", SteamLibrarySettings.Load(_directory).Error!, StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(_directory, "settings.json"), new string(' ', 1024 * 1024 + 1));
            Assert.Contains("1 MiB", SteamLibrarySettings.Load(_directory).Error!, StringComparison.Ordinal);
        }

        [Fact]
        public void PublishedSettingsSchema_UsesEmptyDefaultsAndSupportedHostFieldTypes()
        {
            using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "focusrgb-settings.schema.json")));
            Assert.Equal(1, schema.RootElement.GetProperty("schemaVersion").GetInt32());
            var fields = schema.RootElement.GetProperty("fields").EnumerateArray().ToDictionary(field => field.GetProperty("id").GetString()!);
            Assert.Equal("Steam Path", fields["steamRoot"].GetProperty("displayName").GetString());
            Assert.Equal("Scanned Libraries", fields["extraLibraryFolders"].GetProperty("displayName").GetString());
            Assert.Equal("directory", fields["steamRoot"].GetProperty("format").GetString());
            Assert.Equal("directory-list", fields["extraLibraryFolders"].GetProperty("format").GetString());
            Assert.Equal("string", fields["steamRoot"].GetProperty("type").GetString());
            Assert.Equal("", fields["steamRoot"].GetProperty("default").GetString());
            Assert.Equal("json", fields["extraLibraryFolders"].GetProperty("type").GetString());
            Assert.Empty(fields["extraLibraryFolders"].GetProperty("default").EnumerateArray());
            Assert.Equal("boolean", fields["hideUnavailableGames"].GetProperty("type").GetString());
            Assert.False(fields["hideUnavailableGames"].GetProperty("default").GetBoolean());
            foreach (var id in new[] { "steamStatus", "libraryCount", "gameCount" })
            {
                Assert.True(fields[id].GetProperty("readOnly").GetBoolean());
                Assert.Equal("string", fields[id].GetProperty("type").GetString());
                Assert.Equal("Not scanned yet", fields[id].GetProperty("default").GetString());
            }

            var layout = schema.RootElement.GetProperty("layout").EnumerateArray().ToArray();
            Assert.All(layout, section => Assert.Equal("section", section.GetProperty("type").GetString()));
            Assert.Equal(["Steam Libraries", "Discovery", "Status"], layout.Select(section => section.GetProperty("title").GetString()));
            var items = layout.SelectMany(section => section.GetProperty("items").EnumerateArray()).ToArray();
            Assert.Equal("info", items[0].GetProperty("type").GetString());
            Assert.Contains("steamapps", items[0].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.Equal(fields.Keys.Order(), items.Where(item => item.GetProperty("type").GetString() == "field")
                .Select(item => item.GetProperty("id").GetString()).Order());
        }

        private string Library(string directory, string appId, string name)
        {
            var root = Path.Combine(_directory, directory);
            var apps = Path.Combine(root, "steamapps");
            var install = Path.Combine(apps, "common", name);
            Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(apps, "appmanifest_" + appId + ".acf"),
                $"\"AppState\" {{ \"appid\" \"{appId}\" \"name\" \"{name}\" \"installdir\" \"{name}\" }}");
            File.WriteAllBytes(Path.Combine(install, name + ".exe"), []);
            return root;
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        }

        private sealed class ThrowingLocator : ISteamRootLocator
        {
            public string? FindSteamRoot() => throw new InvalidOperationException("Explicit root or invalid settings must not query automatic detection.");
        }

        private sealed class EmptyLocator : ISteamRootLocator
        {
            public string? FindSteamRoot() => null;
        }
    }
}
