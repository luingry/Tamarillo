using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Tamarillo.Native;

namespace Tamarillo.Core
{
    /// <summary>
    /// The origin Windows records on a downloaded file (its Zone.Identifier stream). What comes out of an
    /// archive keeps the archive's origin, as when Explorer extracts it.
    /// </summary>
    internal static class ZoneIdentifier
    {
        private const int InternetZone = 3;

        /// <summary>The zone recorded on <paramref name="path"/>, or null when it has none.</summary>
        public static int? Read(string path)
        {
            using (SafeFileHandle handle = OpenStream(path, NativeMethods.GENERIC_READ, NativeMethods.OPEN_EXISTING))
            {
                if (handle.IsInvalid)
                {
                    return null;
                }
                using (var stream = new FileStream(handle, FileAccess.Read))
                {
                    var buffer = new byte[4096];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    Match zone = Regex.Match(Encoding.ASCII.GetString(buffer, 0, read), @"^\s*ZoneId\s*=\s*(\d)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                    return zone.Success ? int.Parse(zone.Groups[1].Value) : InternetZone;
                }
            }
        }

        /// <summary>
        /// Gives every file under <paramref name="folder"/> the zone of <paramref name="archive"/>. Best effort: a
        /// file or a disk that cannot hold the mark never fails the extraction.
        /// </summary>
        public static void Propagate(string archive, string folder, CancellationToken token)
        {
            try
            {
                int? zone = Read(archive);
                if (zone == null)
                {
                    return;
                }
                byte[] mark = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=" + zone + "\r\n");
                var pending = new Stack<DirectoryInfo>();
                pending.Push(new DirectoryInfo(folder));
                while (pending.Count > 0)
                {
                    foreach (FileSystemInfo entry in pending.Pop().EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue; // a link: what it points to did not come from the archive
                        }
                        if (entry is DirectoryInfo child)
                        {
                            pending.Push(child);
                        }
                        else
                        {
                            Write(entry, mark);
                        }
                    }
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                Diagnostics.Log?.Warn("Could not keep the archive's origin: " + ex.Message);
            }
        }

        private static void Write(FileSystemInfo file, byte[] mark)
        {
            try
            {
                bool readOnly = (file.Attributes & FileAttributes.ReadOnly) != 0;
                if (readOnly)
                {
                    File.SetAttributes(file.FullName, file.Attributes & ~FileAttributes.ReadOnly);
                }
                try
                {
                    using (SafeFileHandle handle = OpenStream(file.FullName, NativeMethods.GENERIC_WRITE, NativeMethods.CREATE_ALWAYS))
                    {
                        if (handle.IsInvalid)
                        {
                            return;
                        }
                        // -1: writing through this handle leaves the file's own dates alone.
                        long keep = -1;
                        NativeMethods.SetFileTime(handle, IntPtr.Zero, ref keep, ref keep);
                        using (var stream = new FileStream(handle, FileAccess.Write))
                        {
                            stream.Write(mark, 0, mark.Length);
                        }
                    }
                }
                finally
                {
                    if (readOnly)
                    {
                        File.SetAttributes(file.FullName, file.Attributes);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        // FileStream refuses stream names ("file:stream"), so the handle comes from CreateFile. The \\?\ prefix
        // keeps long paths and unusual names (trailing dots) reachable.
        private static SafeFileHandle OpenStream(string path, uint access, uint disposition)
        {
            string full = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
                : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2)
                : @"\\?\" + path;
            return NativeMethods.CreateFile(full + ":Zone.Identifier", access, NativeMethods.FILE_SHARE_ALL, IntPtr.Zero, disposition, 0, IntPtr.Zero);
        }
    }
}
