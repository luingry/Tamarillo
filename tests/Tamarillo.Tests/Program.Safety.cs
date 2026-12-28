using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using SwissTechKnife.Sdk;
using Tamarillo.Core;
using Tamarillo.Engines;
using Tamarillo.Native;
using Tamarillo.Operations;
using Tamarillo.Ui;

namespace Tamarillo.Tests
{
    /// <summary>Handling of files from anywhere: what may run, what must end, what must not be touched.</summary>
    internal static partial class Program
    {
        private static void RunSafety()
        {
            Run("Office (stand-in): macros off, no links, no password dialog, user's instance respected", OfficeSettings);
            Run("Office (stand-in): a stuck conversion ends only its own process", OfficeStuck);
            Run("Password-protected presentations are recognized", ProtectedPresentations);
            Run("Extracted files keep the archive's download mark", DownloadMark);
            Run("Results that would run are shown, not opened", Launchables);
            Run("JSON nesting is limited", JsonDepth);
            Run("Folder links that loop do not stop a ZIP", FolderLoops);
            Run("TAR.GZ takes any name, drive roots and several folders", TarNames);
            Run("ffmpeg in shared folders must have a trusted owner", Ownership);
            Run("JPEG metadata: stops at the end of the picture, drops MPF, keeps ICC", JpegEnd);
            Run("Ending a helper process ends what it started", HelperTree);
            Run("Pinned images close with the module", PinnedClose);
            Run("Media files cannot make ffmpeg open addresses (when installed)", FfmpegStaysLocal);
            Run("Terminal here: \";\" in a folder name", TerminalFolder);
        }

        // ═══ Office ═══

        private static void OfficeSettings()
        {
            string dir = Folder("office");
            string docx = Path.Combine(dir, "a.docx"), xlsx = Path.Combine(dir, "a.xlsx"), pptx = Path.Combine(dir, "a.pptx");
            foreach (string file in new[] { docx, xlsx, pptx })
            {
                File.WriteAllText(file, "PK");
            }

            var word = new FakeOffice { DisplayAlerts = -1 };
            Convert(word, docx, "pdf");
            Assert(word.SecurityWhenOpened == 3 && word.Documents.ReadOnly && !string.IsNullOrEmpty(word.Documents.Password), "Word: macros off, read-only, password given");
            Assert(word.HasQuit && word.Documents.Count == 0, "Word: own instance quits");

            var excel = new FakeOffice { DisplayAlerts = true };
            Convert(excel, xlsx, "csv");
            Assert(excel.SecurityWhenOpened == 3 && excel.Workbooks.UpdateLinks == 0 && excel.Workbooks.ReadOnly && !string.IsNullOrEmpty(excel.Workbooks.Password), "Excel: macros off, links not updated, password given");
            Assert(excel.HasQuit, "Excel: own instance quits");

            var powerPoint = new FakeOffice();
            powerPoint.Presentations.Count = 1;
            Convert(powerPoint, pptx, "pdf");
            Assert(powerPoint.SecurityWhenOpened == 3 && !powerPoint.HasQuit && powerPoint.AutomationSecurity == 1, "PowerPoint of the user: macros off meanwhile, setting put back, not quit");

            var busy = new FakeOffice { DisplayAlerts = true };
            busy.Workbooks.WhileOpen = () => busy.Workbooks.Count++; // the user opens a workbook in it meanwhile
            Convert(busy, xlsx, "pdf");
            Assert(!busy.HasQuit && busy.AutomationSecurity == 1 && (bool)busy.DisplayAlerts && busy.ScreenUpdating, "documents are counted again before quitting");

            var failing = new FakeOffice { DisplayAlerts = -1 };
            failing.Documents.WhileOpen = () => throw new COMException("export");
            Throws<OperationException>(() => Convert(failing, docx, "pdf"), "failure reported");
            Assert(failing.HasQuit && failing.Documents.Count == 0, "after a failure the document is closed and Office quits");

            foreach (FakeOffice stubborn in new[] { new FakeOffice { Security = SecuritySetting.Throws }, new FakeOffice { Security = SecuritySetting.Ignored } })
            {
                Throws<OperationException>(() => Convert(stubborn, docx, "pdf"), "no conversion with macros on");
                Assert(stubborn.SecurityWhenOpened == 0 && stubborn.HasQuit, "the file was never opened");
            }
        }

        private static void OfficeStuck()
        {
            string dir = Folder("office-stuck");
            string docx = Path.Combine(dir, "a.docx");
            File.WriteAllText(docx, "PK");
            string exe = Path.Combine(dir, "WINWORD.EXE");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
            Process Launch() => Process.Start(new ProcessStartInfo(exe, "/k rem /Automation -Embedding")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            });

            using (Process users = Launch())
            {
                try
                {
                    foreach (bool cancel in new[] { true, false })
                    {
                        Process own = null;
                        var office = new FakeOffice { DisplayAlerts = -1 };
                        office.Documents.WhileOpen = () =>
                        {
                            own.WaitForExit(); // a dialog nobody can answer
                            throw new COMException("RPC server unavailable");
                        };
                        using (var cts = new CancellationTokenSource())
                        {
                            Task job = OfficeEngine.ConvertWithOfficeAsync(new FileItem(docx, false), Path.Combine(dir, "~out.pdf"), "pdf", id =>
                            {
                                Assert(id == "Word.Application", "Word asked for");
                                own = Launch();
                                return office;
                            }, cancel ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(1.5), cts.Token);
                            try
                            {
                                if (cancel)
                                {
                                    cts.CancelAfter(1000);
                                    Throws<OperationCanceledException>(() => WaitFor(job), "cancelled");
                                }
                                else
                                {
                                    Throws<OperationException>(() => WaitFor(job), "timed out");
                                }
                                Assert(own.HasExited, "the conversion's Office ended");
                                Assert(!users.HasExited, "the Office already running was left alone");
                            }
                            finally
                            {
                                End(own);
                            }
                        }
                    }

                    // An instance that was already running is never ended, and the job still returns.
                    var release = new ManualResetEventSlim();
                    var shared = new FakeOffice { DisplayAlerts = -1 };
                    shared.Documents.WhileOpen = release.Wait;
                    using (var cts = new CancellationTokenSource(500))
                    {
                        Task job = OfficeEngine.ConvertWithOfficeAsync(new FileItem(docx, false), Path.Combine(dir, "~out2.pdf"), "pdf", id => shared, TimeSpan.FromMinutes(5), cts.Token);
                        Throws<OperationCanceledException>(() => WaitFor(job), "returns although the instance is busy");
                        Assert(!users.HasExited && !shared.HasQuit, "user's instance untouched");
                    }
                    release.Set();
                    for (int i = 0; i < 100 && shared.AutomationSecurity != 1; i++)
                    {
                        Thread.Sleep(20);
                    }
                    Assert(!shared.HasQuit && shared.AutomationSecurity == 1, "and gets its setting back when it answers");
                }
                finally
                {
                    End(users);
                }
            }

            Assert(OfficeProcess.Find(new[] { 1 }, new[] { 1, 2 }, new int[0]) == 2, "the new one");
            Assert(OfficeProcess.Find(new[] { 1 }, new[] { 1, 2, 3 }, new int[0]) == 0, "two new ones: not certain");
            Assert(OfficeProcess.Find(new[] { 1 }, new[] { 1 }, new int[0]) == 0, "already running: the user's");
            Assert(OfficeProcess.Find(new[] { 1 }, new[] { 1 }, new[] { 1 }) == 1, "left from the previous file");
        }

        private static void Convert(FakeOffice office, string input, string ext) => WaitFor(OfficeEngine.ConvertWithOfficeAsync(
            new FileItem(input, false), input + "." + ext, ext, id => office, TimeSpan.FromMinutes(1), CancellationToken.None));

        private static void WaitFor(Task task)
        {
            Assert(((IAsyncResult)task).AsyncWaitHandle.WaitOne(20000), "finished in time");
            task.GetAwaiter().GetResult();
        }

        private static void End(Process process)
        {
            if (process != null && !process.HasExited)
            {
                process.Kill();
                process.WaitForExit();
            }
        }

        private static void ProtectedPresentations()
        {
            string dir = Folder("protected");
            byte[] compound = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            string Make(string name, byte[] header, int gap, byte[] content)
            {
                string path = Path.Combine(dir, name);
                File.WriteAllBytes(path, header.Concat(new byte[gap]).Concat(content).Concat(new byte[100]).ToArray());
                return path;
            }
            byte[] package = Encoding.Unicode.GetBytes("EncryptedPackage");
            byte[] Atom(params byte[] token) => new byte[] { 0, 0, 0xF6, 0x0F, 0x1C, 0, 0, 0, 0x14, 0, 0, 0 }.Concat(token).ToArray();
            Assert(OfficeEngine.IsProtectedPresentation(Make("a.pptx", compound, 2000, package)), "protected PPTX");
            Assert(OfficeEngine.IsProtectedPresentation(Make("edge.pptx", compound, (1 << 20) - 20, package)), "found across two reads");
            Assert(OfficeEngine.IsProtectedPresentation(Make("a.ppt", compound, 600, Atom(0xDF, 0xC4, 0xD1, 0xF3))), "protected PPT");
            Assert(!OfficeEngine.IsProtectedPresentation(Make("b.ppt", compound, 600, Atom(0x5F, 0xC0, 0x91, 0xE3))), "plain PPT");
            Assert(!OfficeEngine.IsProtectedPresentation(Make("b.pptx", Encoding.ASCII.GetBytes("PK\x3\x4____"), 600, package)), "plain PPTX");
        }

        // ═══ Files ═══

        private static void DownloadMark()
        {
            string dir = Folder("mark");
            string source = Path.Combine(dir, "docs");
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            File.WriteAllText(Path.Combine(source, "a.txt"), "a");
            File.WriteAllText(Path.Combine(source, "sub", "ação.txt"), "b");
            var written = new DateTime(2020, 5, 4, 10, 0, 0, DateTimeKind.Local);
            File.SetLastWriteTime(Path.Combine(source, "a.txt"), written);
            File.SetAttributes(Path.Combine(source, "sub", "ação.txt"), FileAttributes.ReadOnly);
            string zip = Execute(new ZipOperation(), source).Outputs.Single();
            string tar = _caps.Tar == null ? null : Execute(new TarGzOperation(), source).Outputs.Single();
            string gz = Path.Combine(dir, "nota.txt.gz");
            using (var gzip = new GZipStream(File.Create(gz), CompressionMode.Compress))
            {
                gzip.WriteByte(65);
            }
            string Extract(string archive)
            {
                string output = Execute(new ExtractOperation(), archive).Outputs.Single();
                return Directory.Exists(output) ? output : Path.GetDirectoryName(output);
            }

            Assert(ZoneIdentifier.Read(zip) == null, "local archive has no mark");
            string plain = Extract(zip);
            Assert(ZoneIdentifier.Read(Path.Combine(plain, "a.txt")) == null, "local archive: no mark added");

            foreach (string archive in new[] { zip, tar }.Where(a => a != null))
            {
                Mark(archive, "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/\r\n");
                string folder = Extract(archive);
                string a = Path.Combine(folder, "a.txt"), b = Path.Combine(folder, "sub", "ação.txt");
                Assert(ZoneIdentifier.Read(a) == 3 && ZoneIdentifier.Read(b) == 3, "every file marked: " + Path.GetExtension(archive));
                Assert(File.ReadAllText(a) == "a" && File.GetLastWriteTime(a) == written, "content and date kept: " + Path.GetExtension(archive));
            }
            string locked = Path.Combine(source, "sub", "ação.txt");
            ZoneIdentifier.Propagate(zip, source, CancellationToken.None);
            Assert(ZoneIdentifier.Read(locked) == 3 && (File.GetAttributes(locked) & FileAttributes.ReadOnly) != 0, "read-only files too, and they stay so");
            Mark(gz, "[ZoneTransfer]\r\nZoneId=4\r\n");
            Extract(gz);
            Assert(ZoneIdentifier.Read(Path.Combine(dir, "nota.txt")) == 4, "same zone, single file");
            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }

        private static void Mark(string path, string content)
        {
            using (SafeFileHandle handle = NativeMethods.CreateFile(path + ":Zone.Identifier", NativeMethods.GENERIC_WRITE, 0, IntPtr.Zero, NativeMethods.CREATE_ALWAYS, 0, IntPtr.Zero))
            using (var stream = new FileStream(handle, FileAccess.Write))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        private static void Launchables()
        {
            foreach (string ext in ("exe com scr pif msi msix appx appinstaller bat cmd ps1 vbs vbe js jse wsf hta lnk url reg cpl jar chm " +
                                    "iso img vhd vhdx appref-ms settingcontent-ms msc py EXE").Split(' '))
            {
                Assert(ShellEngine.RunsWhenOpened(@"C:\a\b." + ext), ext + " is shown in Explorer");
            }
            Assert(ShellEngine.RunsWhenOpened(@"C:\a\foto.jpg.exe") && ShellEngine.RunsWhenOpened(@"C:\a\b.exe. "), "the last extension counts, trailing dots do not");
            Assert(ShellEngine.RunsWhenOpened(@"C:\a\b.fxp"), "a type only Windows' own list has");
            foreach (string ext in ("jpg jpeg png bmp gif tif tiff webp heic avif ico svg mp4 mov mkv webm avi wmv ts mp3 m4a wav flac ogg opus aiff wma " +
                                    "pdf doc docx odt rtf txt md log html xls xlsx ods ppt pptx odp csv tsv json srt vtt zip tar gz 7z rar").Split(' '))
            {
                Assert(!ShellEngine.RunsWhenOpened(@"C:\a\b." + ext), ext + " opens as always");
            }
            Assert(!ShellEngine.RunsWhenOpened(@"C:\a.exe\LEIAME"), "no extension");
        }

        private static void JsonDepth()
        {
            string Nested(int depth) => string.Concat(Enumerable.Repeat("[", depth)) + string.Concat(Enumerable.Repeat("]", depth));
            Assert(Json.Write(Json.Parse(Nested(Json.MaxDepth)), indent: false) == Nested(Json.MaxDepth), "the limit itself works");
            Throws<FormatException>(() => Json.Parse(Nested(Json.MaxDepth + 1)), "one more");
            Throws<FormatException>(() => Json.Parse(string.Concat(Enumerable.Repeat("{\"a\":", 200000))), "objects");
            object value = "x";
            for (int i = 0; i <= Json.MaxDepth; i++)
            {
                value = new List<object> { value };
            }
            Throws<FormatException>(() => Json.Write(value, indent: true), "writing");
            string file = Path.Combine(Folder("json-depth"), "fundo.json");
            File.WriteAllText(file, Nested(200000));
            foreach (string target in new[] { "json-pretty", "csv" })
            {
                Throws<OperationException>(() => Execute(new TextConvertOperation(target), file), "shown as an ordinary error: " + target);
            }
        }

        private static void FolderLoops()
        {
            string dir = Folder("loop");
            string a = Path.Combine(dir, "a"), b = Path.Combine(dir, "b");
            Directory.CreateDirectory(Path.Combine(a, "vazia"));
            Directory.CreateDirectory(b);
            File.WriteAllText(Path.Combine(a, "a.txt"), "a");
            File.WriteAllText(Path.Combine(b, "b.txt"), "b");
            void Link(string link, string target)
            {
                using (Process process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
                {
                    process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                }
                Assert(Directory.Exists(link), "junction made");
            }
            Link(Path.Combine(a, "self"), a);
            Link(Path.Combine(a, "para-b"), b);
            Link(Path.Combine(b, "para-a"), a);
            var files = new List<string>();
            var empty = new List<string>();
            ArchiveEngine.Walk(a, files, empty, CancellationToken.None);
            Assert(files.Select(f => f.Substring(a.Length)).OrderBy(f => f).SequenceEqual(new[] { @"\a.txt", @"\para-b\b.txt" }), "each file once, links followed: " + string.Join(", ", files));
            Assert(empty.Single() == Path.Combine(a, "vazia"), "empty folder kept");
            string zip = Execute(new ZipOperation(), a).Outputs.Single();
            using (ZipArchive archive = ZipFile.OpenRead(zip))
            {
                Assert(archive.Entries.Select(e => e.FullName).OrderBy(n => n).SequenceEqual(new[] { "a/a.txt", "a/para-b/b.txt", "a/vazia/" }), "ZIP made");
            }
            // .NET cannot delete a folder tree with junctions in it.
            foreach (string link in new[] { Path.Combine(a, "self"), Path.Combine(a, "para-b"), Path.Combine(b, "para-a") })
            {
                Directory.Delete(link);
            }
        }

        private static void TarNames()
        {
            Assert(ArchiveEngine.CreateArguments(new[] { new FileItem(@"D:\nota.txt", false) }, @"C:\t\o.tar.gz") == "-czf \"C:\\t\\o.tar.gz\" -C \"D:\\.\" \"nota.txt\"", "drive root");
            Throws<OperationException>(() => ArchiveEngine.CreateArguments(new[] { new FileItem(@"C:\a\x.txt", false), new FileItem(@"D:\a\x.txt", false) }, "o"), "same name, no folder in common");
            if (_caps.Tar == null)
            {
                Console.WriteLine("        (skipped the rest: no tar.exe)");
                return;
            }
            string dir = Folder("tar");
            string one = Path.Combine(dir, "um dois"), two = Path.Combine(dir, "ação");
            Directory.CreateDirectory(Path.Combine(two, "pasta"));
            Directory.CreateDirectory(one);
            string[] names = { "-rf", "@lista.tar", "-C", "coração e pão.txt", "[x] 100%.txt" };
            foreach (string name in names)
            {
                File.WriteAllText(Path.Combine(one, name), name);
            }
            File.WriteAllText(Path.Combine(two, "pasta", "-x.txt"), "dentro");
            string[] inputs = names.Select(n => Path.Combine(one, n)).Concat(new[] { Path.Combine(two, "pasta") }).ToArray();
            string output = Unpack(Execute(new TarGzOperation(), inputs).Outputs.Single());
            Assert(names.All(n => File.ReadAllText(Path.Combine(output, n)) == n), "every name");
            Assert(File.ReadAllText(Path.Combine(output, "pasta", "-x.txt")) == "dentro", "an item of another folder");

            // The same name twice: named from the common folder, here a drive root whenever TEMP is on the Windows drive.
            string windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini");
            string mine = Path.Combine(one, "win.ini");
            File.WriteAllText(mine, "meu");
            if (File.Exists(windows) && string.Equals(Path.GetPathRoot(windows), Path.GetPathRoot(mine), StringComparison.OrdinalIgnoreCase))
            {
                output = Unpack(Execute(new TarGzOperation(), mine, windows).Outputs.Single());
                Assert(File.ReadAllText(Path.Combine(output, mine.Substring(3))) == "meu" && File.Exists(Path.Combine(output, windows.Substring(3))), "both kept");
            }
        }

        private static string Unpack(string archive)
        {
            string folder = Path.Combine(Folder("untar"), Guid.NewGuid().ToString("N").Substring(0, 6));
            ArchiveEngine.ExtractAsync(new FileItem(archive, false), folder, _caps, p => { }, CancellationToken.None).GetAwaiter().GetResult();
            return folder;
        }

        private static void Ownership()
        {
            string file = Path.Combine(Folder("owner"), "ffmpeg.exe");
            File.WriteAllText(file, "x");
            Assert(FileOwnership.IsTrusted(file), "this user's file");
            Assert(FileOwnership.IsTrusted(Path.Combine(Environment.SystemDirectory, "cmd.exe")), "a Windows file");
            SecurityIdentifier me = WindowsIdentity.GetCurrent().User;
            Assert(FileOwnership.IsTrustedOwner(me) && FileOwnership.IsTrustedOwner(new SecurityIdentifier("S-1-5-32-544")) && FileOwnership.IsTrustedOwner(new SecurityIdentifier("S-1-5-18")), "user, administrators, system");
            Assert(!FileOwnership.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.AccountGuestSid, me.AccountDomainSid)), "another account");
            Assert(!FileOwnership.IsTrustedOwner(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)), "everyone's group");
            Assert(!FileOwnership.IsTrustedOwner(new SecurityIdentifier(me.AccountDomainSid.Value + "-987654")), "unknown account of the same domain");
            Assert(FileOwnership.IsTrustedOwner(new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-1001")), "account of a Windows no longer there");
            Assert(Capabilities.FindFfmpeg(file) == file, "a chosen path is used as is");
        }

        private static void JpegEnd()
        {
            string dir = Folder("jpeg-end");
            string plain = WriteImage(Path.Combine(dir, "foto.jpg"), 120, 80, alpha: false);
            byte[] picture = File.ReadAllBytes(plain);
            byte[] Segment(byte marker, string text)
            {
                byte[] body = Encoding.ASCII.GetBytes(text);
                return new byte[] { 0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2) }.Concat(body).ToArray();
            }
            byte[] icc = Segment(0xE2, "ICC_PROFILE\0\x1\x1perfil"), mpf = Segment(0xE2, "MPF\0indice");
            string full = Path.Combine(dir, "celular.jpg");
            File.WriteAllBytes(full, picture.Take(2).Concat(icc).Concat(mpf).Concat(picture.Skip(2)).Concat(picture.Take(2)).Concat(Segment(0xE1, "Exif\0\0local")).Concat(picture.Skip(2)).ToArray());
            string clean = RunSingle(new ImageStripMetadataOperation(), full);
            byte[] after = File.ReadAllBytes(clean);
            Assert(Contains(after, icc) && !Contains(after, Encoding.ASCII.GetBytes("MPF")) && !Contains(after, Encoding.ASCII.GetBytes("local")), "ICC kept; MPF and the second picture gone");
            Assert(after.Length <= picture.Length + icc.Length && after[after.Length - 2] == 0xFF && after[after.Length - 1] == 0xD9, "ends with the picture");
            Assert(Pixels(clean).SequenceEqual(Pixels(plain)), "same pixels");

            // Several scans with tables between them, restart markers, stuffed and fill bytes.
            byte[] sof = Segment(0xC2, "quadro"), dht = Segment(0xC4, "tabela"), sos = Segment(0xDA, "varredura"), com = Segment(0xFE, "comentario");
            byte[] first = { 1, 0xFF, 0x00, 0xFF, 0xD0, 2, 0xFF, 0x00, 0xD9 }, second = { 3, 0xFF, 0xD7, 4, 0xFF };
            byte[] soi = { 0xFF, 0xD8 }, eoi = { 0xFF, 0xD9 };
            byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
            string progressive = Path.Combine(dir, "progressivo.jpg"), stripped = Path.Combine(dir, "limpo.jpg");
            File.WriteAllBytes(progressive, Join(soi, sof, dht, sos, first, com, dht, sos, second, eoi, Encoding.ASCII.GetBytes("video")));
            MetadataStripper.StripJpeg(progressive, stripped);
            Assert(File.ReadAllBytes(stripped).SequenceEqual(Join(soi, sof, dht, sos, first, dht, sos, second, eoi)), "all scans, nothing after the end");
            File.WriteAllBytes(progressive, Join(soi, sof, sos, first));
            MetadataStripper.StripJpeg(progressive, stripped);
            Assert(File.ReadAllBytes(stripped).SequenceEqual(Join(soi, sof, sos, first)), "a picture cut short stays as it was");
        }

        private static byte[] Pixels(string path)
        {
            BitmapSource image = new FormatConvertedBitmap(Decode(path), PixelFormats.Bgr24, null, 0);
            var pixels = new byte[image.PixelWidth * 3 * image.PixelHeight];
            image.CopyPixels(pixels, image.PixelWidth * 3, 0);
            return pixels;
        }

        // ═══ Processes and windows ═══

        private static void HelperTree()
        {
            using (Process process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 40 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
            {
                Task<string> output;
                using (ProcessTree.Of(process))
                {
                    process.StandardOutput.ReadLine();
                    process.StandardOutput.ReadLine(); // ping is running
                    output = process.StandardOutput.ReadToEndAsync();
                }
                Assert(process.WaitForExit(2000), "the process ended");
                Assert(output.Wait(2000), "and the one it started (its output closed)");
            }
        }

        private static void PinnedClose()
        {
            if (Application.Current == null)
            {
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            string dir = Folder("pinned");
            var settings = new SettingsStore(dir);
            settings.Load();
            var controller = new TamarilloController(new FakeContext(dir), settings);
            BitmapSource image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr24, null, new byte[3], 3);
            var closed = new List<string>();
            foreach (string name in new[] { "um", "dois" })
            {
                var window = new FloatWindow(image, name) { Left = -30000, Top = -30000 };
                window.Closed += (s, e) => closed.Add(name);
                controller.Pin(window);
            }
            Assert(closed.Count == 0, "both on screen");
            controller.Dispose();
            Assert(closed.Count == 2, "both closed");
        }

        private static void FfmpegStaysLocal()
        {
            string trim = FfmpegEngine.TrimArguments(@"C:\v\a.mp4", new[] { new TimeRange(0, 1), new TimeRange(2, 3) }, false, Capabilities.Everything);
            Assert(trim.Split(new[] { "-protocol_whitelist file,pipe -ss" }, StringSplitOptions.None).Length == 3, "every trimmed input is limited");

            // A stand-in that writes down its command line, for the other ways ffmpeg is started.
            string dir = Folder("ffmpeg-args");
            string recorder = Path.Combine(dir, "ffmpeg.cmd"), args = Path.Combine(dir, "args.txt");
            File.WriteAllText(recorder, "@echo %*>\"%~dp0args.txt\"\r\n");
            void Limited(string name, Func<Task> start)
            {
                File.Delete(args);
                start().GetAwaiter().GetResult();
                Assert(Regex.IsMatch(File.ReadAllText(args), "-protocol_whitelist file,pipe (-ss \\S+ )?-i "), name + ": input is limited");
            }
            Limited("probe", () => FfmpegEngine.ProbeAsync(recorder, @"C:\v\a.mp4", CancellationToken.None));
            Limited("preview", () => FfmpegEngine.PreviewCopyAsync(recorder, @"C:\v\a.mp4", Path.Combine(dir, "o.mp4"), 480, CancellationToken.None));
            Limited("frame", () => FfmpegEngine.FrameAsync(recorder, @"C:\v\a.mp4", 1, 90, CancellationToken.None));
            Limited("conversion", () => FfmpegEngine.RunAsync(recorder, @"C:\v\a.mp4", Path.Combine(dir, "o.mkv"), "-c copy", p => { }, CancellationToken.None));
            if (!_caps.HasFfmpeg)
            {
                Console.WriteLine("        (skipped the rest: no ffmpeg)");
                return;
            }
            string photo = WriteImage(Path.Combine(dir, "foto.png"), 64, 48, alpha: false), preview = Path.Combine(dir, "previa.mp4");
            Assert(FfmpegEngine.PreviewCopyAsync(_caps.Ffmpeg, photo, preview, 480, CancellationToken.None).GetAwaiter().GetResult(), "preview copies still work");
            Assert(FfmpegEngine.FrameAsync(_caps.Ffmpeg, preview, 0, 48, CancellationToken.None).GetAwaiter().GetResult()?.Length > 0, "and frames");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                string list = Path.Combine(Folder("ffmpeg-local"), "lista.m3u8");
                File.WriteAllText(list, $"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nhttp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/a.ts\n#EXT-X-ENDLIST\n");
                using (var cts = new CancellationTokenSource(8000))
                {
                    try
                    {
                        FfmpegEngine.ProbeAsync(_caps.Ffmpeg, list, cts.Token).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
                Assert(!listener.Pending(), "no connection was made");
            }
            finally
            {
                listener.Stop();
            }
        }

        private static void TerminalFolder()
        {
            Assert(ShellEngine.TerminalArguments(@"C:\a b") == "-d \"C:\\a b\\.\"", "plain folder");
            Assert(ShellEngine.TerminalArguments(@"D:\") == "-d \"D:\\.\"", "drive root");
            Assert(ShellEngine.TerminalArguments(@"C:\a;b") == "-d \"C:\\a\\;b\\.\"", "escaped");
        }

        private sealed class FakeContext : IModuleContext, IModuleLog
        {
            public FakeContext(string dataDirectory) => DataDirectory = dataDirectory;

            public string ModuleId => "tamarillo";

            public Version ModuleVersion => new Version(0, 0, 0);

            public Version HostVersion => new Version(0, 0, 0);

            public string InstallDirectory => DataDirectory;

            public string DataDirectory { get; }

            public Dispatcher Dispatcher => Dispatcher.CurrentDispatcher;

            public IModuleLog Log => this;

            public void Notify(string message, NotificationKind kind = NotificationKind.Info)
            {
            }

            public void ShowModulePage()
            {
            }

            public void Info(string message)
            {
            }

            public void Warn(string message)
            {
            }

            public void Error(string message, Exception exception = null)
            {
            }
        }
    }
}
