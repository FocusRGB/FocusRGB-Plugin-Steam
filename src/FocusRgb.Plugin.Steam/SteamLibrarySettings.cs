using System.Globalization;
using System.Security;
using System.Text.Json;

namespace FocusRgb.Plugin.Steam
{
    internal sealed class SteamLibrarySettings
    {
        public string? SteamRoot { get; private init; }
        public IReadOnlyList<string> ExtraLibraryFolders { get; private init; } = [];
        public bool HideUnavailableGames { get; private init; }
        public string? Error { get; private init; }

        public static SteamLibrarySettings Load(string? dataDirectory)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory)) return new();
            try
            {
                var path = Path.Combine(dataDirectory, "settings.json");
                if (!File.Exists(path)) return new();
                if (new FileInfo(path).Length > 1024 * 1024)
                    return Invalid("The plugin settings exceed 1 MiB. Open Configure and reset them.");
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || root.EnumerateObject().Any(field => field.Name is not ("steamRoot" or "extraLibraryFolders" or "hideUnavailableGames"))
                    || root.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count())
                    return Invalid("Plugin settings must contain only steamRoot, extraLibraryFolders and hideUnavailableGames.");
                var hideUnavailable = false;
                if (root.TryGetProperty("hideUnavailableGames", out var hide))
                {
                    if (hide.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return Invalid("hideUnavailableGames must be a boolean.");
                    }
                    hideUnavailable = hide.GetBoolean();
                }
                string? steamRoot = null;
                if (root.TryGetProperty("steamRoot", out var configured))
                {
                    if (configured.ValueKind != JsonValueKind.String)
                        return Invalid("steamRoot must be a string.");
                    var value = configured.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) steamRoot = NormalizeLibrary(value);
                }
                var extra = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("extraLibraryFolders", out var folders))
                {
                    if (folders.ValueKind != JsonValueKind.Array || folders.GetArrayLength() > SteamCatalogReader.MaximumLibraries)
                        return Invalid("extraLibraryFolders must be an array of at most 64 local library paths.");
                    foreach (var folder in folders.EnumerateArray())
                    {
                        if (folder.ValueKind != JsonValueKind.String)
                            return Invalid("Every extraLibraryFolders entry must be a string.");
                        extra.Add(NormalizeLibrary(folder.GetString()!));
                    }
                }
                return new() { SteamRoot = steamRoot, ExtraLibraryFolders = [.. extra], HideUnavailableGames = hideUnavailable };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
                or JsonException or ArgumentException or NotSupportedException or FormatException)
            {
                return Invalid("Steam paths must be absolute, accessible local folders containing steamapps. Open Configure to correct the settings.");
            }
        }

        internal sealed class DefaultsWriter(string? dataDirectory)
        {
            private readonly Lock _gate = new();
            private string? _root;
            private (int Libraries, int Games)? _completed;
            private IReadOnlyList<string> _libraries = [];

            public void WriteDetectedDefaults(string? detectedRoot)
            {
                lock (_gate)
                {
                    if (_root is not null || string.IsNullOrWhiteSpace(dataDirectory))
                    {
                        return;
                    }
                    _root = "";
                    if (!string.IsNullOrWhiteSpace(detectedRoot))
                    {
                        try { _root = NormalizeLibrary(detectedRoot); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
                            or ArgumentException or NotSupportedException or FormatException) { }
                    }
                    _libraries = DetectedLibraries(_root);
                    Write();
                }
            }

            public void WriteCompletedScan(int libraries, int games)
            {
                lock (_gate)
                {
                    _completed = (libraries, games);
                    Write();
                }
            }

            private void Write()
            {
                if (string.IsNullOrWhiteSpace(dataDirectory) || _root is null)
                {
                    return;
                }
                try
                {
                    Directory.CreateDirectory(dataDirectory);
                    var path = Path.Combine(dataDirectory, "defaults.json");
                    var temporary = path + ".tmp";
                    try
                    {
                        File.WriteAllText(temporary, JsonSerializer.Serialize(new
                        {
                            steamRoot = _root,
                            extraLibraryFolders = _libraries,
                            steamStatus = _root.Length == 0 ? "Not detected" : _root,
                            libraryCount = _completed?.Libraries.ToString(CultureInfo.InvariantCulture) ?? "Not scanned yet",
                            gameCount = _completed?.Games.ToString(CultureInfo.InvariantCulture) ?? "Not scanned yet"
                        }));
                        File.Move(temporary, path, true);
                    }
                    finally
                    {
                        if (File.Exists(temporary)) File.Delete(temporary);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
                    or ArgumentException or NotSupportedException)
                {
                    // Display defaults are optional; failure must not disable discovery or modify saved settings.
                }
            }
        }

        private static string NormalizeLibrary(string value)
        {
            if (value.Length > 4096 || !Path.IsPathFullyQualified(value) || value.Any(char.IsControl)
                || value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
                throw new FormatException("An absolute local library path is required.");
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if (SteamCatalogReader.IsNetworkPath(path) || !Directory.Exists(Path.Combine(path, "steamapps")))
                throw new FormatException("The local Steam library is unavailable.");
            _ = Directory.EnumerateFileSystemEntries(Path.Combine(path, "steamapps")).Take(1).ToArray();
            return path;
        }

        private static IReadOnlyList<string> DetectedLibraries(string root)
        {
            if (root.Length == 0) return [];
            var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
            try
            {
                using var stream = File.OpenRead(Path.Combine(root, "steamapps", "libraryfolders.vdf"));
                const int maximumBytes = 4 * 1024 * 1024;
                if (stream.Length > maximumBytes) return [.. libraries];
                // Bound the actual read as well as the size check, including a concurrently growing file.
                using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                var buffer = new char[maximumBytes + 1];
                var count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count > maximumBytes) return [.. libraries];
                var entries = VdfParser.Parse(new string(buffer, 0, count)).GetObject("libraryfolders");
                foreach (var entry in entries?.Values ?? [])
                {
                    if (libraries.Count >= SteamCatalogReader.MaximumLibraries) break;
                    var path = entry.Value is VdfObject value ? value.GetString("path") : entry.Value as string;
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    try { libraries.Add(NormalizeLibrary(path)); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
                        or ArgumentException or NotSupportedException or FormatException) { }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
                or ArgumentException or NotSupportedException or FormatException) { }
            return [.. libraries];
        }

        private static SteamLibrarySettings Invalid(string error) => new() { Error = error };
    }
}
