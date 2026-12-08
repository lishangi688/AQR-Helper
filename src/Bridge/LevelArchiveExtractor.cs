using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace AQRLiteHelper.Bridge
{
    /// <summary>A playable .adofai file found in a downloaded level.</summary>
    internal sealed class LevelCandidate
    {
        public LevelCandidate(string path, string relativePath, long size)
        {
            Path = path;
            RelativePath = relativePath;
            Size = size;
        }

        public string Path { get; }

        /// <summary>Path inside the extracted level folder, for display.</summary>
        public string RelativePath { get; }

        public long Size { get; }
    }

    internal static class LevelArchiveExtractor
    {
        // Windows MAX_PATH (260) minus the terminating null.
        private const int MaxPathLength = 259;

        private static readonly string[] PreferredNames = { "level", "main" };

        /// <summary>
        /// Extracts the download if it is an archive and returns its .adofai files,
        /// best guess first (see <see cref="RankCandidates"/>).
        /// </summary>
        public static (bool Success, IReadOnlyList<LevelCandidate> Candidates, string Message) ExtractLevel(string downloadedPath)
        {
            if (!IsZipArchive(downloadedPath))
            {
                var info = new FileInfo(downloadedPath);
                return (true, new[] { new LevelCandidate(downloadedPath, info.Name, info.Length) }, string.Empty);
            }

            // "X.zip" extracts to "X"; the old "X.zip.extracted" wasted 14 characters of path.
            var directory = Path.Combine(
                Path.GetDirectoryName(downloadedPath) ?? string.Empty,
                Path.GetFileNameWithoutExtension(downloadedPath));
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                Directory.CreateDirectory(directory);
                ExtractArchive(downloadedPath, directory);

                var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var candidates = RankCandidates(Directory
                    .GetFiles(directory, "*.adofai", SearchOption.AllDirectories)
                    .Select(path => new FileInfo(path))
                    .Select(info => new LevelCandidate(info.FullName, info.FullName.Substring(root.Length), info.Length)));
                if (candidates.Count == 0)
                {
                    return (false, Array.Empty<LevelCandidate>(), "压缩包中没有找到 .adofai 谱面文件。");
                }

                return (true, candidates, string.Empty);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(directory);
                return (false, Array.Empty<LevelCandidate>(), ex.Message);
            }
        }

        /// <summary>
        /// Drops hidden files and backups ("backup" anywhere in the name, unless that
        /// would leave nothing), then ranks "level.adofai" / "main.adofai" first and
        /// the rest by size, largest first: the real chart is usually the biggest file,
        /// while test or simplified versions are smaller.
        /// </summary>
        internal static List<LevelCandidate> RankCandidates(IEnumerable<LevelCandidate> found)
        {
            var visible = found
                .Where(candidate => !Path.GetFileName(candidate.Path).StartsWith(".", StringComparison.Ordinal))
                .ToList();
            var withoutBackups = visible
                .Where(candidate => Path.GetFileName(candidate.Path).IndexOf("backup", StringComparison.OrdinalIgnoreCase) < 0)
                .ToList();

            return (withoutBackups.Count > 0 ? withoutBackups : visible)
                .OrderBy(candidate => PreferredNames.Any(name => Path.GetFileNameWithoutExtension(candidate.Path)
                    .Equals(name, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
                .ThenByDescending(candidate => candidate.Size)
                .ThenBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool IsZipArchive(string path)
        {
            var extension = Path.GetExtension(path);
            if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".adozip", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                using var stream = File.OpenRead(path);
                return stream.Length >= 2 && stream.ReadByte() == 'P' && stream.ReadByte() == 'K';
            }
            catch
            {
                return false;
            }
        }

        private static void ExtractArchive(string archivePath, string directory)
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var names = ZipEntryNames.Read(archivePath);
            using var archive = ZipFile.OpenRead(archivePath);
            var entries = archive.Entries;
            if (names != null && names.Count != entries.Count)
            {
                Main.Mod?.Logger.Warning($"压缩包目录条目数不一致（{names.Count}/{entries.Count}），将使用默认文件名解码。");
                names = null;
            }

            var relativeNames = StripSharedFolders(entries.Select((entry, i) => names?[i] ?? entry.FullName).ToList());

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var entryName = relativeNames[i];
                if (entryName == null)
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Combine(directory, entryName));
                if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("压缩包包含不安全的文件路径。");
                }

                if (destination.Length > MaxPathLength)
                {
                    throw new PathTooLongException(
                        $"解压后的文件路径过长（{destination.Length} 字符，Windows 上限 {MaxPathLength}）。"
                        + "请在 Mod 设置中把谱面保存目录换到更短的路径，例如 D:\\ADOFAI。");
                }

                if (entryName.EndsWith("/", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                var parent = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                using var input = entry.Open();
                using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }

        /// <summary>
        /// Normalizes separators to "/", drops macOS metadata (__MACOSX/) and removes
        /// the leading folders every entry shares, e.g. "Level/Level/x.ogg" becomes
        /// "x.ogg". Levels are often zipped inside one or two long wrapper folders,
        /// which pushes paths past the Windows 260-character limit. Relative layout
        /// is unchanged, so .adofai files still find their assets. Null marks entries
        /// that are skipped.
        /// </summary>
        internal static List<string?> StripSharedFolders(IReadOnlyList<string> entryNames)
        {
            var parsed = entryNames
                .Select(name => name.Replace('\\', '/'))
                .Select(name => name.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : new
                    {
                        IsDirectory = name.EndsWith("/", StringComparison.Ordinal),
                        Parts = name.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                    })
                .ToList();

            // Folders shared by every file. Directory entries are ignored here: an entry
            // for the wrapper folder itself ("A/") must not stop "A/A/" being stripped,
            // and folders are created anyway when their files are written.
            string[]? shared = null;
            var sharedCount = 0;
            foreach (var entry in parsed)
            {
                if (entry == null || entry.IsDirectory || entry.Parts.Length == 0)
                {
                    continue;
                }

                var folderCount = entry.Parts.Length - 1;
                if (shared == null)
                {
                    shared = entry.Parts;
                    sharedCount = folderCount;
                    continue;
                }

                var common = 0;
                while (common < sharedCount && common < folderCount
                       && shared[common].Equals(entry.Parts[common], StringComparison.OrdinalIgnoreCase))
                {
                    common++;
                }

                sharedCount = common;
            }

            return parsed
                .Select(entry =>
                {
                    if (entry == null || entry.Parts.Length <= sharedCount)
                    {
                        return null;
                    }

                    var relative = string.Join("/", entry.Parts.Skip(sharedCount));
                    return entry.IsDirectory ? relative + "/" : relative;
                })
                .ToList();
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }
    }
}
