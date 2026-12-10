using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace AQRLiteHelper.Bridge
{
    /// <summary>
    /// Remembers which archive was downloaded for each level and the server's ETag and
    /// size at the time, so a later request can open the local copy when the server
    /// still has the same file. Stored as a small JSON index in the download folder.
    /// </summary>
    internal static class DownloadCache
    {
        private const string IndexFileName = ".aqr-download-cache.json";

        private static readonly object Sync = new object();

        /// <summary>
        /// Returns the cached archive for <paramref name="levelId"/> if it still exists
        /// with the recorded size, otherwise null.
        /// </summary>
        public static Entry? Find(string directory, int levelId)
        {
            lock (Sync)
            {
                if (!Load(directory).TryGetValue(levelId.ToString(), out var entry)
                    || string.IsNullOrEmpty(entry.ArchivePath)
                    || string.IsNullOrEmpty(entry.ETag))
                {
                    return null;
                }

                var file = new FileInfo(entry.ArchivePath);
                return file.Exists && file.Length == entry.Size ? entry : null;
            }
        }

        public static void Record(string directory, int levelId, string archivePath, RemoteFileInfo remote)
        {
            lock (Sync)
            {
                try
                {
                    var entries = Load(directory);

                    // Archives are named after the level title, so another level with the
                    // same title overwrites the file; drop entries that no longer own it.
                    foreach (var stale in entries
                                 .Where(pair => string.Equals(pair.Value.ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase))
                                 .Select(pair => pair.Key)
                                 .ToList())
                    {
                        entries.Remove(stale);
                    }

                    entries[levelId.ToString()] = new Entry
                    {
                        ArchivePath = archivePath,
                        ETag = remote.ETag,
                        Size = remote.Size,
                        DownloadedAt = DateTime.UtcNow
                    };

                    var path = Path.Combine(directory, IndexFileName);
                    var temporary = path + ".tmp";
                    File.WriteAllText(temporary, JsonConvert.SerializeObject(entries, Formatting.Indented));
                    File.Copy(temporary, path, overwrite: true);
                    File.Delete(temporary);
                }
                catch (Exception ex)
                {
                    Main.Mod?.Logger.Warning($"保存下载记录失败：{ex.Message}");
                }
            }
        }

        private static Dictionary<string, Entry> Load(string directory)
        {
            var path = Path.Combine(directory, IndexFileName);
            try
            {
                if (File.Exists(path))
                {
                    return JsonConvert.DeserializeObject<Dictionary<string, Entry>>(File.ReadAllText(path))
                           ?? new Dictionary<string, Entry>();
                }
            }
            catch (Exception ex)
            {
                Main.Mod?.Logger.Warning($"读取下载记录失败，将重新下载：{ex.Message}");
            }

            return new Dictionary<string, Entry>();
        }

        internal sealed class Entry
        {
            public string ArchivePath { get; set; } = string.Empty;
            public string ETag { get; set; } = string.Empty;
            public long Size { get; set; }
            public DateTime DownloadedAt { get; set; }
        }
    }
}
