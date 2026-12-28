using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tamarillo.Core;
using Tamarillo.Native;
using Tamarillo.Operations;

namespace Tamarillo.Engines
{
    /// <summary>
    /// ZIP with System.IO.Compression (streamed, cancellable, byte-accurate progress); every other archive
    /// format through Windows' bundled bsdtar (tar.exe: tar, gz, bz2, xz, 7z and rar on recent builds).
    /// </summary>
    internal static class ArchiveEngine
    {
        /// <summary>Zips files and folders (recursively), named relative to their parent folder.</summary>
        public static void CreateZip(IReadOnlyList<FileItem> items, string output, Action<double> progress, CancellationToken token)
        {
            var entries = new List<KeyValuePair<string, string>>(); // entry name → file path ("" path = empty folder)
            foreach (FileItem item in items)
            {
                string root = item.Folder ?? string.Empty;
                if (item.IsDirectory)
                {
                    var files = new List<string>();
                    var emptyFolders = new List<string>();
                    Walk(item.Path, files, emptyFolders, token);
                    entries.AddRange(files.Select(file => new KeyValuePair<string, string>(Relative(root, file), file)));
                    entries.AddRange(emptyFolders.Select(dir => new KeyValuePair<string, string>(Relative(root, dir) + "/", string.Empty)));
                }
                else
                {
                    entries.Add(new KeyValuePair<string, string>(Relative(root, item.Path), item.Path));
                }
            }

            long total = Math.Max(1, entries.Where(e => e.Value.Length > 0).Sum(e => new FileInfo(e.Value).Length));
            long done = 0;
            var buffer = new byte[81920];
            using (var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (KeyValuePair<string, string> entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Value.Length == 0)
                    {
                        zip.CreateEntry(entry.Key);
                        continue;
                    }
                    ZipArchiveEntry zipEntry = zip.CreateEntry(entry.Key, CompressionLevel.Optimal);
                    zipEntry.LastWriteTime = File.GetLastWriteTime(entry.Value);
                    using (var source = new FileStream(entry.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (Stream target = zipEntry.Open())
                    {
                        int read;
                        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            target.Write(buffer, 0, read);
                            done += read;
                            progress((double)done / total);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Every file and every empty folder under <paramref name="root"/>. Junctions and links are followed, except
        /// one that leads back to a folder already on the way to it, which would never end.
        /// </summary>
        internal static void Walk(string root, List<string> files, List<string> emptyFolders, CancellationToken token)
        {
            // Folder, and the real paths of the folders whose links led to it.
            var pending = new Stack<KeyValuePair<string, string[]>>();
            pending.Push(new KeyValuePair<string, string[]>(root, Array.Empty<string>()));
            while (pending.Count > 0)
            {
                KeyValuePair<string, string[]> folder = pending.Pop();
                bool empty = true;
                foreach (FileSystemInfo entry in new DirectoryInfo(folder.Key).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    empty = false;
                    string path = Path.Combine(folder.Key, entry.Name);
                    if (!(entry is DirectoryInfo))
                    {
                        files.Add(path);
                        continue;
                    }
                    string[] trail = folder.Value;
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        string target = NativeMethods.RealPath(path).TrimEnd('\\') + "\\";
                        trail = trail.Concat(new[] { NativeMethods.RealPath(folder.Key).TrimEnd('\\') + "\\" }).ToArray();
                        if (trail.Any(passed => passed.StartsWith(target, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                    }
                    pending.Push(new KeyValuePair<string, string[]>(path, trail));
                }
                if (empty)
                {
                    emptyFolders.Add(folder.Key);
                }
            }
        }

        /// <summary>
        /// Extracts into <paramref name="folder"/> (created). Refuses entries that escape it (zip-slip). The files keep
        /// the archive's download mark, so Windows treats them as it treats the archive.
        /// </summary>
        public static async Task ExtractAsync(FileItem archive, string folder, Capabilities caps, Action<double> progress, CancellationToken token)
        {
            await ExtractFilesAsync(archive, folder, caps, progress, token).ConfigureAwait(false);
            ZoneIdentifier.Propagate(archive.Path, folder, token);
        }

        private static async Task ExtractFilesAsync(FileItem archive, string folder, Capabilities caps, Action<double> progress, CancellationToken token)
        {
            Directory.CreateDirectory(folder);
            if (archive.Extension == "zip")
            {
                ExtractZip(archive.Path, folder, progress, token);
                return;
            }
            if (archive.Extension == "gz" && !archive.Path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            {
                // A single gzip'd file, not a tarball.
                string name = Path.GetFileNameWithoutExtension(archive.Path);
                using (var source = new FileStream(archive.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var gzip = new GZipStream(source, CompressionMode.Decompress))
                using (var target = new FileStream(Path.Combine(folder, name), FileMode.CreateNew))
                {
                    await gzip.CopyToAsync(target, 81920, token).ConfigureAwait(false);
                }
                return;
            }
            if (caps.Tar == null)
            {
                throw new OperationException("Este Windows não tem o tar.exe para abrir este formato.");
            }
            await RunTarAsync(caps.Tar, $"-xf \"{archive.Path}\" -C \"{folder}\"", token).ConfigureAwait(false);
            progress(1);
        }

        /// <summary>tar.gz of files and folders.</summary>
        public static Task CreateTarGzAsync(IReadOnlyList<FileItem> items, string output, Capabilities caps, CancellationToken token)
        {
            if (caps.Tar == null)
            {
                throw new OperationException("Este Windows não tem o tar.exe.");
            }
            return RunTarAsync(caps.Tar, CreateArguments(items, output), token);
        }

        /// <summary>
        /// tar's arguments for <paramref name="items"/>, each named relative to its own folder. Items that share a name
        /// are named from the folder they have in common instead, so neither replaces the other when extracted.
        /// </summary>
        internal static string CreateArguments(IReadOnlyList<FileItem> items, string output)
        {
            bool sameName = items.Select(i => i.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() < items.Count;
            string common = sameName ? CommonFolder(items) : null;
            var args = new StringBuilder($"-czf \"{output}\"");
            string current = null;
            foreach (FileItem item in items)
            {
                string root = common ?? item.Folder ?? item.Path;
                if (!string.Equals(root, current, StringComparison.OrdinalIgnoreCase))
                {
                    // "\." because a quote after a drive root's backslash ("D:\") would be read as part of the path.
                    args.Append(" -C \"").Append(root.TrimEnd('\\')).Append("\\.\"");
                    current = root;
                }
                string name = item.Folder == null ? "." : Relative(root, item.Path);
                // tar reads a leading "-" as an option and "@" as an archive to copy from.
                args.Append(" \"").Append(name[0] == '-' || name[0] == '@' ? "./" + name : name).Append('"');
            }
            return args.ToString();
        }

        /// <summary>The deepest folder that holds every item.</summary>
        private static string CommonFolder(IReadOnlyList<FileItem> items)
        {
            for (string folder = items[0].Folder; folder != null; folder = Path.GetDirectoryName(folder))
            {
                string prefix = folder.TrimEnd('\\') + "\\";
                if (items.All(i => i.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    return folder;
                }
            }
            throw new OperationException("Há itens com o mesmo nome em discos diferentes. Compacte-os separadamente.");
        }

        private static void ExtractZip(string path, string folder, Action<double> progress, CancellationToken token)
        {
            string root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            using (ZipArchive zip = ZipFile.OpenRead(path))
            {
                long total = Math.Max(1, zip.Entries.Sum(e => e.Length));
                long done = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string target = Path.GetFullPath(Path.Combine(root, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new OperationException("O arquivo compactado contém caminhos inválidos.");
                    }
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, overwrite: false);
                    done += entry.Length;
                    progress((double)done / total);
                }
            }
        }

        /// <summary>
        /// After extracting into a temp folder: if it holds a single item, that item is the result (no
        /// "project/project-main/..." double nesting); otherwise the folder itself is.
        /// </summary>
        public static string SingleChildOrSelf(string folder)
        {
            string[] children = Directory.GetFileSystemEntries(folder);
            return children.Length == 1 ? children[0] : folder;
        }

        private static async Task RunTarAsync(string tar, string args, CancellationToken token)
        {
            var info = new ProcessStartInfo(tar, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            using (Process process = Process.Start(info))
            using (ProcessTree.Of(process))
            {
                try
                {
                    process.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
                catch
                {
                }
                Task<string> errors = process.StandardError.ReadToEndAsync();
                while (!process.HasExited)
                {
                    token.ThrowIfCancellationRequested(); // leaving ends the process
                    await Task.Delay(100).ConfigureAwait(false);
                }
                string detail = await errors.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    Diagnostics.Log?.Warn("tar failed: " + detail);
                    throw new OperationException("Este formato não pôde ser aberto neste Windows.");
                }
            }
        }

        private static string Relative(string root, string path)
        {
            string relative = string.IsNullOrEmpty(root) ? Path.GetFileName(path) : path.Substring(root.TrimEnd('\\').Length).TrimStart('\\');
            return relative.Replace('\\', '/');
        }
    }
}
