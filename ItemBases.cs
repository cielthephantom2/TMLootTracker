namespace TMLootTracker
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using Newtonsoft.Json;

    // Metadata path -> BaseType name and 2D art path. Loaded from itemBases.json next to the plugin
    // DLL; names of items newer than that file are learned from the game while playing.
    internal static class ItemBases
    {
        private static Dictionary<string, string[]> known = new(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, string> namesById = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string> Learned = new(StringComparer.OrdinalIgnoreCase);

        internal static void Load(string pluginDirectory)
        {
            try
            {
                var data = JsonConvert.DeserializeObject<Dictionary<string, string[]>>(
                    File.ReadAllText(Path.Join(pluginDirectory, "itemBases.json")));
                if (data == null) return;
                var paths = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (path, value) in data)
                {
                    if (value is not { Length: 2 }) continue;
                    paths[path] = value;
                    ids[Path.GetFileName(path)] = value[0];
                }

                known = paths;
                namesById = ids;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // Without the file, labels fall back to learned names or the last path segment.
            }
        }

        internal static bool IsKnown(string path) => known.ContainsKey(path) || Learned.ContainsKey(path);

        internal static void Learn(string path, string name)
        {
            if (!string.IsNullOrWhiteSpace(name)) Learned[path] = name.Trim();
        }

        internal static string? Name(string path) =>
            known.TryGetValue(path, out var value) ? value[0] : Learned.GetValueOrDefault(path);

        // Sessions saved by older versions only stored the last path segment.
        internal static string NameFromId(string id) => namesById.GetValueOrDefault(id, id);

        internal static string Art(string path) => known.TryGetValue(path, out var value) ? value[1] : string.Empty;
    }
}
