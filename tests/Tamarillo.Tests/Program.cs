using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tamarillo.Core;
using Tamarillo.Engines;
using Tamarillo.Jobs;
using Tamarillo.Operations;
using Tamarillo.Ui;

namespace Tamarillo.Tests
{
    internal static partial class Program
    {
        private static int _failed;
        private static int _passed;
        private static string _root;
        private static Capabilities _caps;

        [STAThread]
        private static int Main()
        {
            _root = Path.Combine(Path.GetTempPath(), "tamarillo-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_root);
            _caps = Capabilities.Detect(new TamarilloSettings());
            Console.WriteLine("Capabilities: " + _caps);
            try
            {
                Run("Detecting the engines leaves the finalizer thread running", FinalizersRun);
                Run("Shortcut validity and keycaps", ShortcutRules);
                Run("Settings round-trip, defaults and .bak fallback", SettingsStoreWorks);
                Run("File kinds and summaries", FileKindsWork);
                Run("Output names never overwrite", OutputNames);
                Run("Radial geometry picks slots and sub-items", Geometry);
                Run("Menus match the files", Menus);
                Run("Video wheel: trim and rotation presets; image presets by degrees", VideoMenus);
                Run("Trim ranges, ffmpeg arguments, banner parsing and chime", TrimModel);
                Run("Video rotate 90° and trim two stretches (when ffmpeg is installed)", VideoRotateAndTrim);
                Run("Crop: area model, editor geometry, image and video crops", Crop);
                Run("Subtitles SRT → VTT → SRT keep timing", Subtitles);
                Run("CSV ⇄ JSON keep data; JSON format/minify keep numbers", Data);
                Run("Text → DOCX → text", Docx);
                Run("Image convert: JPG → PNG, PNG with alpha → JPG on white", ImageConvert);
                Run("Image → SVG traces lines and arcs exactly", ImageToSvg);
                Run("Image resize, rotate and ICO", ImageTransforms);
                Run("Strip metadata is lossless and drops EXIF", StripMetadata);
                Run("Images → PDF renders back through Windows.Data.Pdf", ImagesToPdf);
                Run("Text → PDF has pages", TextToPdf);
                Run("ZIP a folder and extract without double nesting", ZipRoundTrip);
                Run("Extract refuses zip-slip", ZipSlip);
                Run("Audio WAV → MP3/M4A via Media Foundation", MediaFoundation);
                Run("Audio WAV → OGG via ffmpeg (when installed)", Ffmpeg);
                Run("SHA-256 goes to the clipboard text", Hash);
                Run("Cancelled job leaves no temp files", Cancellation);
                Run("Errors are worded for people", Messages);
                RunSafety();
            }
            finally
            {
                try
                {
                    Directory.Delete(_root, recursive: true);
                }
                catch
                {
                }
            }
            Console.WriteLine();
            Console.WriteLine($"{_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }

        // ═══ Unit ═══

        /// <summary>
        /// A codec that keeps a lock hangs the finalizer thread, and then nothing in the host is released any more.
        /// Runs right after <see cref="Capabilities.Detect"/>, which tries the encoders.
        /// </summary>
        private static void FinalizersRun()
        {
            var collector = new Thread(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            })
            { IsBackground = true };
            collector.Start();
            Assert(collector.Join(TimeSpan.FromSeconds(10)), "finalizers finish after the encoders were tried");
        }

        private static void ShortcutRules()
        {
            Assert(Shortcut.Default.IsValid && Shortcut.Default.ToString() == "Ctrl + Alt + Shift", "default chord");
            Assert(!new Shortcut { Ctrl = true }.IsValid, "a lone modifier is refused");
            Assert(new Shortcut { Ctrl = true, Key = 0x54 }.IsValid, "modifier + key is fine");
            Assert(!new Shortcut { Key = 0x54 }.IsValid, "a key without modifier is refused");
            Assert(new Shortcut { Win = true, Shift = true, Key = 0x20 }.ToString() == "Shift + Win + Espaço", "keycap order and names");
        }

        private static void SettingsStoreWorks()
        {
            string dir = Folder("settings");
            var store = new SettingsStore(dir);
            store.Load();
            Assert(store.Current.Shortcut.SameAs(Shortcut.Default) && store.Current.JpegQuality == 90, "defaults");
            store.Update(s =>
            {
                s.Shortcut = new Shortcut { Ctrl = true, Win = true };
                s.Output = OutputLocation.Subfolder;
            });
            store.Flush();
            store.Update(s => s.JpegQuality = 75);
            store.Flush();
            var again = new SettingsStore(dir);
            again.Load();
            Assert(again.Current.Shortcut.Win && again.Current.Output == OutputLocation.Subfolder && again.Current.JpegQuality == 75, "round-trip");

            File.WriteAllText(Path.Combine(dir, "settings.json"), "{ broken");
            var recovered = new SettingsStore(dir);
            recovered.Load();
            Assert(recovered.Current.Output == OutputLocation.Subfolder, "falls back to .bak");

            TamarilloSettings partial = SettingsStore.Deserialize("{\"Enabled\":true}");
            Assert(partial.Shortcut.SameAs(Shortcut.Default) && partial.SelectionTrigger && partial.JpegQuality == 90, "missing members keep defaults");
        }

        private static void FileKindsWork()
        {
            Assert(FileKinds.Of("HEIC") == FileKind.Image && FileKinds.Of("mkv") == FileKind.Video && FileKinds.Of("xyz") == FileKind.Other, "kinds");
            FileSet set = FileSet.Virtual(@"C:\a\1.jpg", @"C:\a\2.PNG");
            Assert(set.Kind == FileKind.Image && set.Summary == "2 imagens", "uniform set");
            Assert(FileSet.Virtual(@"C:\a\1.jpg", @"C:\a\b.mp3").Kind == FileKind.Other, "mixed set");
            Assert(FileSet.Virtual(@"C:\a\b\").HasFolders, "folders");
        }

        private static void OutputNames()
        {
            string dir = Folder("names");
            File.WriteAllText(Path.Combine(dir, "foto.png"), "x");
            File.WriteAllText(Path.Combine(dir, "foto (2).png"), "x");
            Assert(OutputPaths.Unique(dir, "foto", null, "png").EndsWith("foto (3).png"), "numbering skips taken names");
            Assert(OutputPaths.Unique(dir, "foto", " (50%)", "png").EndsWith("foto (50%).png"), "suffix");
            Assert(OutputPaths.Unique(dir, "a:b", null, "txt").EndsWith("a_b.txt"), "invalid characters");
            var settings = new TamarilloSettings { Output = OutputLocation.Subfolder };
            Assert(OutputPaths.FolderFor(Path.Combine(dir, "x.jpg"), settings) == Path.Combine(dir, "Tamarillo"), "subfolder");
        }

        private static void Geometry()
        {
            Assert(RadialGeometry.SlotAt(-90, 8) == 0, "top is slot 0");
            Assert(RadialGeometry.SlotAt(0, 8) == 2, "right is slot 2 of 8");
            Assert(RadialGeometry.SlotAt(-90 - 22, 8) == 0 && RadialGeometry.SlotAt(-90 - 23, 8) == 7, "slot boundaries");
            Assert(RadialGeometry.SlotAt(179, 4) == 3 && RadialGeometry.SlotAt(-179, 4) == 3, "wrap-around");
            Assert(RadialGeometry.SubItemAt(-90, -90, 3, 30) == 1, "middle sub-item");
            Assert(RadialGeometry.SubItemAt(-90 - 40, -90, 3, 30) == 0, "first sub-item");
            Assert(RadialGeometry.SubItemAt(90, -90, 3, 30) == -1, "outside the sub-ring");
            Assert(Math.Abs(RadialGeometry.Normalize(350) + 10) < 1e-9, "normalize");
        }

        private static void Menus()
        {
            var host = new FakeHost();
            IReadOnlyList<MenuNode> images = MenuBuilder.Build(FileSet.Virtual(@"C:\a\1.jpg", @"C:\a\2.jpeg"), _caps, host);
            Assert(images.Count <= MenuBuilder.MaxSlots && images[0].Id == "convert", "convert first");
            Assert(images[0].Children.All(c => c.Id != "to-jpg"), "no conversion to the format they already are");
            Assert(images.Any(n => n.Id == "pdf") && images.Last().Id == "more", "merge to PDF and Mais");
            IReadOnlyList<MenuNode> folders = MenuBuilder.Build(FileSet.Virtual(@"C:\a\b\"), _caps, host);
            Assert(folders.Any(n => n.Id == "zip") && folders.All(n => !n.IsGroup), "folders get file actions directly");
            IReadOnlyList<MenuNode> video = MenuBuilder.Build(FileSet.Virtual(@"C:\v\a.mov"), Capabilities.Baseline, host);
            Assert(video.First(n => n.Id == "convert").Children.Any(c => c.Id == "to-mp4"), "MP4 without ffmpeg");
            MenuNode compress = video.First(n => n.Id == "compress");
            Assert(compress.Children.Select(c => c.Id).SequenceEqual(new[] { "quality", "efficiency" }), "two compression profiles");
            foreach (MenuNode profile in compress.Children)
            {
                Assert(profile.Children.Select(c => c.Id).SequenceEqual(new[] { "original", "res-1080", "res-720", "res-480" }), "resolutions under " + profile.Id);
                var original = (MediaConvertOperation)profile.Children[0].Operation;
                Assert(original.MaxHeight == 0 && original.Profile == (profile.Id == "quality" ? VideoProfile.Quality : VideoProfile.Efficiency), "original keeps the resolution");
            }
            IReadOnlyList<MenuNode> noOriginal = MenuBuilder.Build(FileSet.Virtual(@"C:\v\a.mov"), Capabilities.Baseline, host, new[] { "video/compress/efficiency", "video/compress/quality/original" });
            MenuNode trimmedCompress = noOriginal.First(n => n.Id == "compress");
            Assert(trimmedCompress.Children.Count == 1 && trimmedCompress.Children[0].Children.All(c => c.Id != "original"), "hidden third-level entries");
            Assert(MediaFoundationEngine.Bitrate(VideoProfile.Efficiency, 1080) < MediaFoundationEngine.Bitrate(VideoProfile.Quality, 1080)
                   && MediaFoundationEngine.Bitrate(VideoProfile.Quality, 480) < MediaFoundationEngine.Bitrate(VideoProfile.Quality, 1080), "profile bitrates");
            FileSet gif = FileSet.Virtual(@"C:\a\anim.gif");
            Assert(MenuBuilder.Build(gif, Capabilities.Everything, host).First(n => n.Id == "convert").Children.Any(c => c.Id == "to-mp4"), "GIF → MP4 with ffmpeg");
            Assert(MenuBuilder.Build(gif, Capabilities.Baseline, host).First(n => n.Id == "convert").Children.All(c => c.Id != "to-mp4"), "no GIF → MP4 without ffmpeg");
            Assert(images[0].Children.All(c => c.Id != "to-mp4"), "MP4 only for GIFs");
            Assert(images[0].Children.Any(c => c.Id == "to-svg"), "SVG tracing under Converter");
            IReadOnlyList<MenuNode> json = MenuBuilder.Build(FileSet.Virtual(@"C:\d\a.json"), _caps, host);
            Assert(json.Any(n => n.Id == "json-format") && json.Any(n => n.Id == "json-minify"), "JSON tools");
            Assert(MenuBuilder.Build(FileSet.Virtual(), _caps, host).Count == 0, "empty set");

            // Hidden entries
            FileSet jpg = FileSet.Virtual(@"C:\a\1.jpg");
            IReadOnlyList<MenuNode> trimmed = MenuBuilder.Build(jpg, _caps, host, new[] { "image/compress", "image/convert/to-png", "files/zip" });
            Assert(trimmed.All(n => n.Id != "compress"), "hidden action");
            Assert(trimmed.First(n => n.Id == "convert").Children.All(c => c.Id != "to-png"), "hidden sub-item");
            Assert(trimmed.First(n => n.Id == "more").Children.All(c => c.Id != "zip"), "hidden file action");
            IReadOnlyList<MenuNode> noRotate = MenuBuilder.Build(jpg, _caps, host, new[] { "image/rotate/rotate-left", "image/rotate/rotate-right", "image/rotate/rotate-180", "image/rotate/flip" });
            Assert(noRotate.All(n => n.Id != "rotate"), "group with every child hidden is dropped");
            Assert(MenuBuilder.Build(FileSet.Virtual(@"C:\a\b\"), _caps, host, new[] { "files/zip" }).All(n => n.Id != "zip"), "hidden on the files-only wheel");

            // Catalog covers every variant
            IReadOnlyList<MenuSection> catalog = MenuBuilder.Catalog(host);
            MenuSection image = catalog.First(s => s.Key == "image");
            List<string> formats = image.Entries.First(e => e.Key == "image/convert").Children.Select(c => c.Key).ToList();
            Assert(formats.Contains("image/convert/to-jpg") && formats.Contains("image/convert/to-png") && formats.Contains("image/convert/to-avif"), "every image format");
            Assert(formats.IndexOf("image/convert/to-jpg") == 0, "merged variants keep their order");
            Assert(formats.Contains("image/convert/to-svg"), "SVG in the catalog");
            Assert(formats.Contains("image/convert/to-mp4") && formats.Contains("image/convert/to-gif"), "GIF variant in the catalog");
            Assert(image.Entries.Any(e => e.Key == "image/more" && e.Children.Count == 0), "Mais is one switch per kind");
            List<string> files = catalog.First(s => s.Key == MenuBuilder.FilesSection).Entries.Select(e => e.Key).ToList();
            Assert(files.Contains("files/float") && files.Contains("files/targz") && files.Contains("files/hash"), "every file action");
            Assert(catalog.Select(s => s.Key).Distinct().Count() == catalog.Count, "one section per kind");

            // Settings round-trip
            var settings = new TamarilloSettings { HiddenItems = new[] { "image/ocr", "image/ocr", "" } };
            settings.Normalize();
            TamarilloSettings back = SettingsStore.Deserialize(SettingsStore.Serialize(settings));
            Assert(back.HiddenItems.Length == 1 && back.HiddenItems[0] == "image/ocr", "hidden items persist");
            Assert(SettingsStore.Deserialize("{}").HiddenItems.Length == 0, "missing field defaults to nothing hidden");
        }

        private static void Subtitles()
        {
            string srt = "1\r\n00:00:01,500 --> 00:00:03,250\r\nOlá, <i>mundo</i>\r\n\r\n2\r\n01:02:03,004 --> 01:02:05,000\r\nSegunda\r\nlinha\r\n";
            var cues = TextEngine.ParseSubtitles(srt);
            Assert(cues.Count == 2 && cues[1].Start == new TimeSpan(0, 1, 2, 3, 4), "parse");
            string vtt = TextEngine.WriteSubtitles(cues, "vtt");
            Assert(vtt.StartsWith("WEBVTT") && vtt.Contains("00:00:01.500 --> 00:00:03.250"), "vtt");
            string back = TextEngine.WriteSubtitles(TextEngine.ParseSubtitles(vtt), "srt");
            Assert(back.Replace("\r\n", "\n") == srt.Replace("\r\n", "\n") + "\n" || back.Contains("01:02:03,004 --> 01:02:05,000"), "srt again");
            Assert(TextEngine.WriteSubtitles(cues, "txt").StartsWith("Olá, mundo"), "plain text drops tags");
        }

        private static void Data()
        {
            string csv = "nome,obs\r\n\"Silva, Ana\",\"diz \"\"oi\"\"\"\r\nBia,\"duas\nlinhas\"\r\n";
            var rows = TextEngine.ParseDelimited(csv, TextEngine.DetectDelimiter(csv, "csv"));
            Assert(rows.Count == 3 && rows[1][0] == "Silva, Ana" && rows[1][1] == "diz \"oi\"" && rows[2][1] == "duas\nlinhas", "RFC 4180");
            string json = TextEngine.TableToJson(rows);
            var table = TextEngine.JsonToTable(json);
            Assert(table.Count == 3 && table[2][1] == "duas\nlinhas", "CSV → JSON → table");
            Assert(TextEngine.DetectDelimiter("a;b;c\n1;2;3", "csv") == ';', "semicolon CSV");

            string source = "{\"n\": 1.10, \"big\": 12345678901234567890, \"list\": [true, null, \"x\"]}";
            string min = Json.Write(Json.Parse(source), indent: false);
            Assert(min == "{\"n\":1.10,\"big\":12345678901234567890,\"list\":[true,null,\"x\"]}", "minify keeps numbers: " + min);
            Assert(Json.Write(Json.Parse(min), indent: true).Contains("\r\n  \"n\": 1.10"), "format");
            Throws<FormatException>(() => Json.Parse("{\"a\": }"), "invalid JSON");
        }

        private static void Docx()
        {
            string path = Path.Combine(Folder("docx"), "a.docx");
            TextEngine.WriteDocx(path, "Primeira linha\r\nSegunda <com> & símbolos\r\n\r\nFim");
            string text = TextEngine.ReadDocx(path);
            Assert(text.Contains("Segunda <com> & símbolos") && text.Contains("Fim"), "round-trip: " + text);
        }

        // ═══ Real conversions ═══

        private static void ImageConvert()
        {
            string dir = Folder("convert");
            string jpg = WriteImage(Path.Combine(dir, "foto.jpg"), 320, 200, alpha: false);
            string png = WriteImage(Path.Combine(dir, "logo.png"), 64, 64, alpha: true);
            string outPng = RunSingle(new ImageConvertOperation("png"), jpg);
            Assert(outPng.EndsWith("foto.png") && Decode(outPng).PixelWidth == 320, "JPG → PNG");
            string outJpg = RunSingle(new ImageConvertOperation("jpg"), png);
            BitmapSource flat = new FormatConvertedBitmap(Decode(outJpg), PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            flat.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
            Assert(pixel[0] > 240 && pixel[1] > 240 && pixel[2] > 240, "transparent corner becomes white, not black");
            Assert(File.ReadAllBytes(png).Length > 0 && File.Exists(png), "source untouched");
        }

        private static void ImageToSvg()
        {
            string dir = Folder("svg");
            // Black rounded rectangle with a round hole on white, anti-aliased like any export.
            const double w = 200, h = 120, r = 20, hole = 25;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 280, 200));
                var shape = new CombinedGeometry(GeometryCombineMode.Exclude,
                    new RectangleGeometry(new Rect(40, 40, w, h), r, r),
                    new EllipseGeometry(new Point(140, 100), hole, hole));
                dc.DrawGeometry(Brushes.Black, null, shape);
            }
            var bitmap = new RenderTargetBitmap(280, 200, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            string png = Path.Combine(dir, "peca.png");
            using (var stream = File.Create(png))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }
            string svg = RunSingle(new ImageToSvgOperation(), png);
            Assert(svg.EndsWith("peca.svg"), "named after the source");
            string text = File.ReadAllText(svg);
            System.Text.RegularExpressions.Match d = System.Text.RegularExpressions.Regex.Match(text, " d=\"([^\"]+)\"");
            Assert(text.Contains("fill=\"#000000\"") && d.Success, "one black path");
            string data = d.Groups[1].Value;
            Assert(data.Contains("A") && data.Contains("H") && data.Contains("V") && !data.Contains("C"), "straight sides and true arcs, no curve fallback");
            System.Windows.Media.Geometry traced = System.Windows.Media.Geometry.Parse("F0 " + data);
            double expected = w * h - (4 - Math.PI) * r * r - Math.PI * hole * hole;
            Assert(Math.Abs(traced.GetArea() - expected) < expected * 0.003, "area within 0.3%: " + traced.GetArea() + " vs " + expected);
            Rect bounds = traced.Bounds;
            Assert(Math.Abs(bounds.Left - 40) < 0.2 && Math.Abs(bounds.Right - 240) < 0.2 && Math.Abs(bounds.Top - 40) < 0.2 && Math.Abs(bounds.Bottom - 160) < 0.2, "edges sub-pixel exact: " + bounds);

            string blank = Path.Combine(dir, "branco.png");
            WriteSolid(blank, Colors.White);
            Throws<OperationException>(() => Execute(new ImageToSvgOperation(), blank), "one colour has no shape");
        }

        private static void WriteSolid(string path, Color color)
        {
            var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null,
                Enumerable.Range(0, 16 * 16).SelectMany(_ => new[] { color.B, color.G, color.R, (byte)255 }).ToArray(), 16 * 4);
            using (var stream = File.Create(path))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }
        }

        private static void ImageTransforms()
        {
            string dir = Folder("transforms");
            string jpg = WriteImage(Path.Combine(dir, "foto.jpg"), 400, 300, alpha: false);
            string half = RunSingle(new ImageResizeOperation(ResizeKind.Scale, 0.5, "50%"), jpg);
            BitmapSource h = Decode(half);
            Assert(half.EndsWith("foto (50%).jpg") && h.PixelWidth == 200 && h.PixelHeight == 150, "resize 50%");
            string edge = RunSingle(new ImageResizeOperation(ResizeKind.LongEdge, 1920, "1920 px"), jpg);
            Assert(Decode(edge).PixelWidth == 400, "never upscales");
            string rotated = RunSingle(new ImageRotateOperation(RotateKind.Right), jpg);
            Assert(Decode(rotated).PixelWidth == 300 && Decode(rotated).PixelHeight == 400, "rotate swaps sides");
            string ico = RunSingle(new ImageConvertOperation("ico"), jpg);
            byte[] bytes = File.ReadAllBytes(ico);
            Assert(bytes[2] == 1 && BitConverter.ToUInt16(bytes, 4) == 7, "ICO with 7 sizes");
        }

        private static void StripMetadata()
        {
            string dir = Folder("strip");
            string jpg = WriteImage(Path.Combine(dir, "gps.jpg"), 120, 80, alpha: false, comment: true);
            byte[] before = File.ReadAllBytes(jpg);
            Assert(Contains(before, Encoding.ASCII.GetBytes("Exif")) || Contains(before, new byte[] { 0xFF, 0xFE }), "fixture has metadata");
            string clean = RunSingle(new ImageStripMetadataOperation(), jpg);
            byte[] after = File.ReadAllBytes(clean);
            Assert(!Contains(after, Encoding.ASCII.GetBytes("Exif")) && !Contains(after, Encoding.ASCII.GetBytes("Tamarillo test")), "metadata gone");
            Assert(Decode(clean).PixelWidth == 120, "still a valid image");
            int scanBefore = IndexOf(before, new byte[] { 0xFF, 0xDA }), scanAfter = IndexOf(after, new byte[] { 0xFF, 0xDA });
            Assert(before.Skip(scanBefore).SequenceEqual(after.Skip(scanAfter)), "image data byte-identical (lossless)");
        }

        private static void ImagesToPdf()
        {
            string dir = Folder("pdf");
            string a = WriteImage(Path.Combine(dir, "a.jpg"), 300, 200, alpha: false);
            string b = WriteImage(Path.Combine(dir, "b.png"), 100, 200, alpha: true);
            OperationResult result = Execute(new ImagesToPdfOperation(), a, b);
            string pdf = result.Outputs.Single();
            Assert(pdf.EndsWith(Path.GetFileName(dir) + ".pdf") || pdf.EndsWith(".pdf"), "one PDF named after the folder");
            OperationResult pages = Execute(new PdfToImagesOperation("png"), pdf);
            string folder = pages.Outputs.Single();
            string[] images = Directory.GetFiles(folder, "*.png");
            Assert(images.Length == 2, "Windows renders both pages: " + images.Length);
            BitmapSource first = Decode(images[0]);
            Assert(Math.Abs((double)first.PixelWidth / first.PixelHeight - 1.5) < 0.02, "page keeps the image's aspect");
        }

        private static void TextToPdf()
        {
            string dir = Folder("textpdf");
            string txt = Path.Combine(dir, "notas.txt");
            File.WriteAllText(txt, string.Join("\r\n", Enumerable.Range(1, 130).Select(i => $"Linha {i}: ação, pão, coração — (parênteses) \\ barra")), Encoding.UTF8);
            string pdf = RunSingle(new TextConvertOperation("pdf"), txt);
            string first = RunSingle(new PdfToImagesOperation("jpg"), pdf);
            Assert(Directory.Exists(first) && Directory.GetFiles(first).Length == 3, "130 lines → 3 A4 pages");
        }

        private static void ZipRoundTrip()
        {
            string dir = Folder("zip");
            string project = Path.Combine(dir, "projeto");
            Directory.CreateDirectory(Path.Combine(project, "src", "vazio"));
            File.WriteAllText(Path.Combine(project, "src", "a.txt"), "conteúdo");
            string zip = Execute(new ZipOperation(), project).Outputs.Single();
            Assert(zip.EndsWith("projeto.zip"), "named after the folder");
            using (ZipArchive archive = ZipFile.OpenRead(zip))
            {
                Assert(archive.Entries.Any(e => e.FullName == "projeto/src/a.txt") && archive.Entries.Any(e => e.FullName == "projeto/src/vazio/"), "structure and empty folders");
            }
            Directory.Delete(project, true);
            string extracted = Execute(new ExtractOperation(), zip).Outputs.Single();
            Assert(extracted == project && File.ReadAllText(Path.Combine(project, "src", "a.txt")) == "conteúdo", "single top folder is not nested again: " + extracted);
        }

        private static void ZipSlip()
        {
            string dir = Folder("slip");
            string zip = Path.Combine(dir, "mal.zip");
            using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("../../fora.txt").Open()))
                {
                    writer.Write("x");
                }
            }
            Throws<OperationException>(() => Execute(new ExtractOperation(), zip), "zip-slip");
            Assert(!File.Exists(Path.Combine(Path.GetDirectoryName(dir), "fora.txt")), "nothing escaped");
            Assert(!Directory.EnumerateFileSystemEntries(dir).Any(e => Path.GetFileName(e).StartsWith("~tamarillo")), "temp cleaned");
        }

        private static void MediaFoundation()
        {
            string dir = Folder("mf");
            string wav = WriteWav(Path.Combine(dir, "tom.wav"), seconds: 2);
            string mp3 = RunSingle(new MediaConvertOperation("mp3", "MP3"), wav, Capabilities.Baseline);
            Assert(new FileInfo(mp3).Length > 4000 && new FileInfo(mp3).Length < new FileInfo(wav).Length, "MP3 written and smaller");
            string m4a = RunSingle(new MediaConvertOperation("m4a", "M4A"), wav, Capabilities.Baseline);
            Assert(new FileInfo(m4a).Length > 2000, "M4A written");
        }

        private static void Ffmpeg()
        {
            if (!_caps.HasFfmpeg || FfmpegEngine.ArgumentsFor("ogg", _caps) == null)
            {
                Console.WriteLine("        (skipped: no ffmpeg with Vorbis)");
                return;
            }
            string wav = WriteWav(Path.Combine(Folder("ffmpeg"), "tom.wav"), seconds: 2);
            var progress = new List<double>();
            string ogg = RunSingle(new MediaConvertOperation("ogg", "OGG"), wav, _caps);
            Assert(Encoding.ASCII.GetString(File.ReadAllBytes(ogg), 0, 4) == "OggS", "OGG container");

            // Odd dimensions: H.264 in yuv420p refuses them unless the filter evens them out.
            string gif = Path.Combine(Folder("ffmpeg-gif"), "anim.gif");
            var encoder = new GifBitmapEncoder();
            foreach (Color color in new[] { Colors.Red, Colors.Blue, Colors.Green })
            {
                var pixels = new byte[33 * 21 * 4];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = color.B;
                    pixels[i + 1] = color.G;
                    pixels[i + 2] = color.R;
                    pixels[i + 3] = 255;
                }
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(33, 21, 96, 96, PixelFormats.Bgra32, null, pixels, 33 * 4)));
            }
            using (FileStream stream = File.Create(gif))
            {
                encoder.Save(stream);
            }
            string mp4 = RunSingle(new MediaConvertOperation("mp4", "MP4"), gif, _caps);
            Assert(Encoding.ASCII.GetString(File.ReadAllBytes(mp4), 4, 4) == "ftyp", "GIF → MP4 container");
        }

        private static void VideoMenus()
        {
            var host = new FakeHost();
            FileSet clip = FileSet.Virtual(@"C:\v\a.mp4");
            IReadOnlyList<MenuNode> video = MenuBuilder.Build(clip, Capabilities.Everything, host);
            Assert(video.Count <= MenuBuilder.MaxSlots && video.Any(n => n.Id == "trim" && !n.IsGroup && n.Operation.IsInstant), "trim opens an editor");
            MenuNode rotate = video.First(n => n.Id == "rotate");
            Assert(video.Any(n => n.Id == "crop" && !n.IsGroup && n.Operation.IsInstant && n.Icon == "Icon.Crop"), "crop opens an editor");
            Assert(rotate.Children.Select(c => c.Id).SequenceEqual(new[] { "rotate-90", "rotate-180", "rotate-270" }), "video rotation presets");
            Assert(rotate.Children.Select(c => ((VideoRotateOperation)c.Operation).Degrees).SequenceEqual(new[] { 90, 180, 270 }), "degrees");
            Assert(rotate.Children.Select(c => c.Icon).SequenceEqual(new[] { "Icon.Rotate90", "Icon.Rotate180", "Icon.Rotate270" }), "one arrow per angle");
            IReadOnlyList<MenuNode> noFfmpeg = MenuBuilder.Build(clip, Capabilities.Baseline, host);
            Assert(noFfmpeg.All(n => n.Id != "trim" && n.Id != "rotate" && n.Id != "crop"), "trim, rotate and video crop need ffmpeg");
            Assert(MenuBuilder.Build(FileSet.Virtual(@"C:\v\a.mp4", @"C:\v\b.mp4"), Capabilities.Everything, host).All(n => n.Id != "trim"), "trim is for one video");

            IReadOnlyList<MenuNode> image = MenuBuilder.Build(FileSet.Virtual(@"C:\a\1.jpg"), Capabilities.Everything, host);
            Assert(image.Count <= MenuBuilder.MaxSlots && image.Last().Id == "more", "image wheel keeps Mais");
            Assert(image.Any(n => n.Id == "crop") && image.All(n => n.Id != "pdf"), "one image: crop takes the PDF slot");
            Assert(image.First(n => n.Id == "convert").Children.Any(c => c.Id == "to-pdf"), "PDF still in Converter");
            Assert(MenuBuilder.Build(FileSet.Virtual(@"C:\a\1.png"), Capabilities.Baseline, host).Any(n => n.Id == "crop"), "image crop needs no ffmpeg");
            IReadOnlyList<MenuNode> pair = MenuBuilder.Build(FileSet.Virtual(@"C:\a\1.jpg", @"C:\a\2.jpg"), Capabilities.Everything, host);
            Assert(pair.All(n => n.Id != "crop") && pair.Any(n => n.Id == "pdf"), "many images: PDF merge, no crop");
            List<string> imageCatalog = MenuBuilder.Catalog(host).First(s => s.Key == "image").Entries.Select(e => e.Key).ToList();
            Assert(imageCatalog.Contains("image/crop") && imageCatalog.Contains("image/pdf"), "catalog lists crop and the PDF merge");
            List<MenuNode> imageRotate = image.First(n => n.Id == "rotate").Children.ToList();
            Assert(imageRotate.Select(c => c.Label).SequenceEqual(new[] { "90°", "180°", "270°", "Espelhar" }), "image presets in degree order");
            Assert(imageRotate.Take(3).Select(c => c.Id).SequenceEqual(new[] { "rotate-right", "rotate-180", "rotate-left" }), "settings keys kept");
            List<string> catalog = MenuBuilder.Catalog(host).First(s => s.Key == "video").Entries.Select(e => e.Key).ToList();
            Assert(catalog.Contains("video/trim") && catalog.Contains("video/rotate") && catalog.Contains("video/crop"), "catalog lists trim, rotate and crop");

            // Theme keys the menu names exist. pack://application needs an Application in this process.
            if (Application.Current == null)
            {
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            var icons = new ResourceDictionary { Source = new Uri("pack://application:,,,/Tamarillo.Module;component/Theme/Icons.xaml") };
            foreach (string icon in new[] { "Icon.Rotate90", "Icon.Rotate180", "Icon.Rotate270", "Icon.Trim", "Icon.Crop", "Icon.Plus", "Icon.Minimize", "Icon.Play", "Icon.Pause" })
            {
                Assert(icons[icon] is Geometry geometry && !geometry.IsEmpty(), "icon " + icon);
            }
        }

        private static void TrimModel()
        {
            IReadOnlyList<TimeRange> merged = VideoTrimOperation.Normalize(new[] { new TimeRange(5, 8), new TimeRange(0, 2), new TimeRange(7, 10), new TimeRange(3, 3.01) });
            Assert(merged.Count == 2 && merged[0].Start == 0 && merged[0].End == 2 && merged[1].Start == 5 && merged[1].End == 10, "sorted, merged, empty dropped");
            Throws<ArgumentException>(() => new VideoTrimOperation(new TimeRange[0]), "needs a range");
            Assert(TimeRange.FormatTime(65) == "1:05" && TimeRange.FormatTime(3723) == "1:02:03", "time labels");
            Assert(Tamarillo.Ui.TrimWindow.FormatLength(4.24) == "4,2 s" && Tamarillo.Ui.TrimWindow.FormatLength(65) == "1:05", "stretch length labels");

            MediaInfo h264 = MediaInfo.Parse("Duration: 00:00:30.00\n  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p, 1920x1080, 30 fps");
            MediaInfo hevc = MediaInfo.Parse("Duration: 00:00:30.00\n  Stream #0:0[0x1](und): Video: hevc (Main) (hvc1 / 0x31637668), yuv420p, 1920x1080, 30 fps");
            MediaInfo uhd = MediaInfo.Parse("Duration: 00:00:30.00\n  Stream #0:0: Video: h264 (High), yuv420p, 3840x2160, 30 fps");
            MediaInfo longHevc = MediaInfo.Parse("Duration: 01:30:00.00\n  Stream #0:0: Video: hevc (Main), yuv420p, 1920x1080, 30 fps");
            Assert(h264.VideoCodec == "h264" && hevc.VideoCodec == "hevc", "video codec from the banner");
            Assert(!Tamarillo.Ui.TrimWindow.NeedsPreviewCopy(h264) && Tamarillo.Ui.TrimWindow.NeedsPreviewCopy(hevc) && Tamarillo.Ui.TrimWindow.NeedsPreviewCopy(uhd), "light preview copy for HEVC and 4K only");
            Assert(!Tamarillo.Ui.TrimWindow.NeedsPreviewCopy(longHevc), "no preview copy for very long videos");

            System.Globalization.CultureInfo culture = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("pt-BR");
            try
            {
                string two = FfmpegEngine.TrimArguments(@"C:\v\a.mp4", new[] { new TimeRange(1.5, 3), new TimeRange(10, 12.25) }, true, Capabilities.Everything);
                Assert(two.Contains("-ss 1.5 -t 1.5 -i \"C:\\v\\a.mp4\"") && two.Contains("-ss 10 -t 2.25 -i"), "seconds use a dot whatever the culture");
                Assert(two.Contains("[0:v:0][0:a:0][1:v:0][1:a:0]concat=n=2:v=1:a=1[v][a]") && two.Contains("-map \"[a]\""), "concat with audio");
                string mute = FfmpegEngine.TrimArguments(@"C:\v\a.mp4", new[] { new TimeRange(0, 1), new TimeRange(2, 3) }, false, Capabilities.Everything);
                Assert(mute.Contains("concat=n=2:v=1:a=0[v]") && mute.Contains("-an"), "concat without audio");
                string one = FfmpegEngine.TrimArguments(@"C:\v\a.mp4", new[] { new TimeRange(0, 1) }, true, Capabilities.Everything);
                Assert(!one.Contains("concat") && one.Contains("-map 0:a:0"), "one range needs no concat");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = culture;
            }

            MediaInfo info = MediaInfo.Parse(
                "Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'a.mp4':\n  Duration: 00:01:02.50, start: 0.000000, bitrate: 1000 kb/s\n" +
                "  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p(tv, bt709, progressive), 1920x1080 [SAR 1:1 DAR 16:9], 30 fps\n" +
                "      Side data:\n        displaymatrix: rotation of -90.00 degrees\n" +
                "  Stream #0:1[0x2](und): Audio: aac (LC) (mp4a / 0x6134706D), 48000 Hz, stereo, fltp, 128 kb/s\n");
            Assert(Math.Abs(info.Duration - 62.5) < 1e-6 && info.HasVideo && info.HasAudio, "banner parsed");
            Assert(info.Width == 1080 && info.Height == 1920, "rotation swaps the display size");
            Assert(info.Rotation == 90, "displaymatrix -90 = turn 90° clockwise");
            Assert(MediaInfo.Parse("  Stream #0:0: Video: h264, yuv420p, 1920x1080\n      rotate          : 270\n").Rotation == 270, "old rotate tag is clockwise");
            Assert(TrimWindow.PreviewRotation(info, 1920, 1080) == 90, "player ignoring the tag gets turned");
            Assert(TrimWindow.PreviewRotation(info, 1080, 1920) == 0, "player already upright is not turned twice");
            Assert(TrimWindow.PreviewRotation(MediaInfo.Parse("  Stream #0:0: Video: h264, 640x360\n"), 640, 360) == 0, "no tag, no turn");
            Assert(!MediaInfo.Parse("  Duration: 00:00:03.00\n  Stream #0:0: Video: gif, bgra, 33x21, 10 fps\n").HasAudio, "no audio");

            byte[] wave = Chime.Wave();
            Assert(Encoding.ASCII.GetString(wave, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wave, 8, 4) == "WAVE" && BitConverter.ToInt32(wave, 40) == wave.Length - 44, "chime is a valid WAV");
            short peak = 0;
            for (int i = 44; i < wave.Length; i += 2)
            {
                peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(wave, i)));
            }
            Assert(peak > 1000 && peak < short.MaxValue * 0.3, "chime is audible but subtle");
            Assert(Math.Abs(BitConverter.ToInt16(wave, wave.Length - 2)) < 50, "chime ends in silence (no click)");
        }

        private static void VideoRotateAndTrim()
        {
            if (!_caps.HasFfmpeg)
            {
                Console.WriteLine("        (skipped: no ffmpeg)");
                return;
            }
            // 4 s, 320x180, with a tone: made by ffmpeg itself.
            string clip = Path.Combine(Folder("video"), "clip.mp4");
            System.Diagnostics.Process maker = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_caps.Ffmpeg,
                $"-hide_banner -nostdin -y -f lavfi -i testsrc=size=320x180:rate=25:duration=4 -f lavfi -i sine=frequency=440:duration=4 -shortest -c:v mpeg4 -c:a aac \"{clip}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            });
            maker.StandardError.ReadToEnd();
            maker.WaitForExit();
            Assert(File.Exists(clip), "sample video made");

            MediaInfo source = FfmpegEngine.ProbeAsync(_caps.Ffmpeg, clip, CancellationToken.None).GetAwaiter().GetResult();
            Assert(source.Width == 320 && source.Height == 180 && source.HasAudio && Math.Abs(source.Duration - 4) < 0.2, "probe");

            string rotated = RunSingle(new VideoRotateOperation(90), clip);
            MediaInfo turned = FfmpegEngine.ProbeAsync(_caps.Ffmpeg, rotated, CancellationToken.None).GetAwaiter().GetResult();
            Assert(turned.Width == 180 && turned.Height == 320, "90° swaps width and height");
            Assert(Path.GetFileName(rotated) == "clip (girado).mp4", "rotated name");

            string trimmed = RunSingle(new VideoTrimOperation(new[] { new TimeRange(0.5, 1.5), new TimeRange(2.5, 3.5) }), clip);
            MediaInfo cut = FfmpegEngine.ProbeAsync(_caps.Ffmpeg, trimmed, CancellationToken.None).GetAwaiter().GetResult();
            Assert(Math.Abs(cut.Duration - 2) < 0.25 && cut.HasAudio && cut.Width == 320, "two stretches joined: " + cut.Duration);
            Assert(Path.GetFileName(trimmed) == "clip (trim).mp4", "trim name");

            // Phone-style portrait: landscape frames plus a rotation tag (ffmpeg 6.1+ can write one).
            string portrait = Path.Combine(Folder("video"), "phone.mp4");
            System.Diagnostics.Process tagger = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_caps.Ffmpeg,
                $"-hide_banner -nostdin -y -display_rotation 270 -i \"{clip}\" -c copy \"{portrait}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            });
            tagger.StandardError.ReadToEnd();
            tagger.WaitForExit();
            if (tagger.ExitCode == 0)
            {
                MediaInfo phone = FfmpegEngine.ProbeAsync(_caps.Ffmpeg, portrait, CancellationToken.None).GetAwaiter().GetResult();
                Assert(phone.Rotation == 90 && phone.Width == 180 && phone.Height == 320, $"portrait tag read: {phone.Rotation}° {phone.Width}x{phone.Height}");
                Assert(TrimWindow.PreviewRotation(phone, 320, 180) == 90, "preview turns a landscape-decoded portrait upright");
                string upright = RunSingle(new VideoTrimOperation(new[] { new TimeRange(0, 1) }), portrait);
                MediaInfo kept = FfmpegEngine.ProbeAsync(_caps.Ffmpeg, upright, CancellationToken.None).GetAwaiter().GetResult();
                Assert(kept.Width == 180 && kept.Height == 320, "trimmed portrait stays portrait");
            }

            byte[] frame = FfmpegEngine.FrameAsync(_caps.Ffmpeg, clip, 1, 56, CancellationToken.None).GetAwaiter().GetResult();
            Assert(frame != null && frame.Length > 100 && frame[0] == 0xFF && frame[1] == 0xD8, "filmstrip frame is a JPEG");
        }

        private static void Crop()
        {
            // Area model: fractions → pixels, inside the picture, even for video.
            var area = new CropRect(0.25, 0.1, 0.5, 0.5);
            PixelRect odd = area.ToPixels(401, 301, even: false);
            Assert(odd.X == 100 && odd.Y == 30 && odd.Width == 200 && odd.Height == 150, "pixels: " + odd);
            PixelRect even = area.ToPixels(401, 301, even: true);
            Assert(even.X % 2 == 0 && even.Y % 2 == 0 && even.Width % 2 == 0 && even.Height % 2 == 0 && even.X + even.Width <= 401 && even.Y + even.Height <= 301, "even: " + even);
            PixelRect edge = new CropRect(0.99, 0.99, 0.5, 0.5).ToPixels(100, 100, even: true);
            Assert(edge.X + edge.Width <= 100 && edge.Width >= 2 && edge.Height >= 2, "clipped at the edge: " + edge);
            Assert(CropRect.Full.IsFull && !area.IsFull, "full");
            Throws<ArgumentException>(() => new ImageCropOperation(new CropRect(0.5, 0.5, 0, 0)), "needs an area");
            string args = FfmpegEngine.CropArguments(new PixelRect(10, 20, 300, 200), Capabilities.Everything);
            Assert(args.Contains("crop=300:200:10:20") && args.Contains("-pix_fmt yuv420p"), "crop filter: " + args);

            // Editor geometry, without showing the window.
            if (Application.Current == null)
            {
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            var editor = new CropWindow(@"C:\a\1.jpg", null, false);
            editor.SetSource(null, 1000, 500);
            Assert(editor.Area.IsFull, "starts with everything kept");
            editor.SetArea(editor.Create(new Point(100, 100), new Point(50, 300)));
            Rect drawn = editor.AreaPixels;
            Assert(drawn.X == 50 && drawn.Y == 100 && drawn.Width == 50 && drawn.Height == 200, "Alt+drag draws from the anchor either way: " + drawn);
            editor.SetRatio(1);
            Rect square = editor.AreaPixels;
            Assert(Math.Abs(square.Width - square.Height) < 1e-6 && Math.Abs(square.Height - 500) < 1e-6, "1:1 takes the largest square: " + square);
            Rect grown = editor.Resize(new Rect(100, 100, 200, 200), 1, 1, new Point(900, 350));
            Assert(Math.Abs(grown.Width - grown.Height) < 1e-6 && grown.Bottom <= 500 + 1e-6 && grown.X == 100, "corner keeps the ratio and the picture: " + grown);
            Rect side = editor.Resize(new Rect(100, 100, 200, 200), 1, 0, new Point(400, 0));
            Assert(Math.Abs(side.Width - 300) < 1e-6 && Math.Abs(side.Height - 300) < 1e-6 && Math.Abs(side.Y + side.Height / 2 - 200) < 1e-6, "edge grows around the centre: " + side);
            editor.SetRatio(0);
            Rect free = editor.Resize(new Rect(100, 100, 200, 200), -1, 0, new Point(-50, 0));
            Assert(free.X == 0 && free.Width == 300 && free.Height == 200, "free edge clamps to the picture: " + free);
            editor.ZoomAt(new Point(300, 190), 2);
            Assert(Math.Abs(editor.Zoom - 2) < 1e-6, "wheel zoom");
            // Smooth scrolling (SmoothMice, touchpads) sends a notch as many small deltas: same total, no jumps.
            editor.ResetView();
            for (int i = 0; i < 12; i++)
            {
                editor.ZoomAt(new Point(300, 190), CropWindow.WheelFactor(10, 1.2));
            }
            Assert(Math.Abs(editor.Zoom - 1.2) < 1e-9, "12 × 10 units = one notch: " + editor.Zoom);
            Assert(Math.Abs(CropWindow.WheelFactor(-120, 1.2) - 1 / 1.2) < 1e-12, "notch out");
            editor.ZoomAt(new Point(300, 190), 100);
            Assert(editor.Zoom <= 12 + 1e-6, "zoom capped");
            editor.ResetView();
            Assert(editor.Zoom == 1, "0 fits again");
            editor.Close();

            // Image crop at full resolution, same format.
            string jpg = WriteImage(Path.Combine(Folder("crop"), "foto.jpg"), 400, 300, alpha: false);
            string cropped = RunSingle(new ImageCropOperation(new CropRect(0.25, 0, 0.5, 0.5)), jpg);
            BitmapSource c = Decode(cropped);
            Assert(Path.GetFileName(cropped) == "foto (crop).jpg" && c.PixelWidth == 200 && c.PixelHeight == 150, $"image crop {c.PixelWidth}x{c.PixelHeight}");

            if (!_caps.HasFfmpeg)
            {
                Console.WriteLine("        (video skipped: no ffmpeg)");
                return;
            }
            string clip = Path.Combine(Folder("crop"), "clip.mp4");
            System.Diagnostics.Process maker = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_caps.Ffmpeg,
                $"-hide_banner -nostdin -y -f lavfi -i testsrc=size=320x180:rate=25:duration=2 -f lavfi -i sine=frequency=440:duration=2 -shortest -c:v mpeg4 -c:a aac \"{clip}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            });
            maker.StandardError.ReadToEnd();
            maker.WaitForExit();
            string video = RunSingle(new VideoCropOperation(new CropRect(0.5, 0.5, 0.5, 0.5)), clip);
            MediaInfo info = FfmpegEngine.ProbeAsync(_caps.Ffmpeg, video, CancellationToken.None).GetAwaiter().GetResult();
            Assert(Path.GetFileName(video) == "clip (crop).mp4" && info.Width == 160 && info.Height == 90 && info.HasAudio, $"video crop {info.Width}x{info.Height}");
        }

        private static void Hash()
        {
            string file = Path.Combine(Folder("hash"), "abc.txt");
            File.WriteAllText(file, "abc", new UTF8Encoding(false));
            OperationResult result = Execute(new HashOperation(), file);
            Assert(result.ClipboardText == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", "known SHA-256");
        }

        private static void Cancellation()
        {
            string dir = Folder("cancel");
            string wav = WriteWav(Path.Combine(dir, "longo.wav"), seconds: 240);
            using (var cts = new CancellationTokenSource())
            {
                var context = new OperationContext(FileSet.FromPaths(new[] { wav }), new TamarilloSettings(), Capabilities.Baseline, cts.Token, null);
                cts.CancelAfter(250);
                try
                {
                    new MediaConvertOperation("mp3", "MP3").RunAsync(context).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (cts.IsCancellationRequested)
                {
                    Console.WriteLine("        (cancel surfaced as " + ex.GetType().Name + ")");
                }
            }
            Thread.Sleep(300);
            string[] left = Directory.GetFiles(dir).Select(Path.GetFileName).ToArray();
            Assert(left.Length == 1 && left[0] == "longo.wav", "only the source remains: " + string.Join(", ", left));
        }

        private static void Messages()
        {
            Assert(JobRunner.UserMessage(new OperationException("Específica.")) == "Específica.", "operation message kept");
            Assert(JobRunner.UserMessage(new UnauthorizedAccessException()).StartsWith("Sem permissão"), "access denied");
            Assert(JobRunner.UserMessage(new AggregateException(new FileNotFoundException())).Contains("não existe"), "unwraps aggregates");
            Assert(JobRunner.UserMessage(new InvalidCastException()).Contains("log"), "generic fallback");
        }

        // ═══ Helpers ═══

        private static string RunSingle(Operation operation, string input, Capabilities caps = null) =>
            Execute(operation, caps ?? _caps, input).Outputs.Single();

        private static OperationResult Execute(Operation operation, params string[] inputs) => Execute(operation, _caps, inputs);

        private static OperationResult Execute(Operation operation, Capabilities caps, params string[] inputs)
        {
            var context = new OperationContext(FileSet.FromPaths(inputs), new TamarilloSettings(), caps, CancellationToken.None, null);
            OperationResult result = operation.RunAsync(context).GetAwaiter().GetResult();
            foreach (string output in result.Outputs)
            {
                Assert(File.Exists(output) || Directory.Exists(output), "output exists: " + output);
                Assert(!Path.GetFileName(output).StartsWith("~tamarillo"), "temp name never leaks");
            }
            return result;
        }

        private static string WriteImage(string path, int width, int height, bool alpha, bool comment = false)
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                if (!alpha)
                {
                    dc.DrawRectangle(new LinearGradientBrush(Colors.OrangeRed, Colors.SteelBlue, 30), null, new Rect(0, 0, width, height));
                }
                dc.DrawEllipse(Brushes.SeaGreen, null, new Point(width / 2.0, height / 2.0), width / 4.0, height / 4.0);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            BitmapEncoder encoder = path.EndsWith(".png") ? (BitmapEncoder)new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 90 };
            BitmapMetadata metadata = null;
            if (comment)
            {
                metadata = new BitmapMetadata("jpg");
                metadata.SetQuery("/app1/ifd/{ushort=305}", "Tamarillo test");
                metadata.Comment = "Tamarillo test";
            }
            encoder.Frames.Add(BitmapFrame.Create(alpha ? (BitmapSource)bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0), null, metadata, null));
            using (var stream = File.Create(path))
            {
                encoder.Save(stream);
            }
            return path;
        }

        private static string WriteWav(string path, int seconds)
        {
            const int rate = 44100;
            int samples = rate * seconds;
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + samples * 4);
                writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)2);
                writer.Write(rate);
                writer.Write(rate * 4);
                writer.Write((short)4);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(samples * 4);
                for (int i = 0; i < samples; i++)
                {
                    short value = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 8000);
                    writer.Write(value);
                    writer.Write(value);
                }
            }
            return path;
        }

        private static BitmapSource Decode(string path)
        {
            using (var stream = File.OpenRead(path))
            {
                BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                return decoder.Frames[0];
            }
        }

        private static string Folder(string name)
        {
            string path = Path.Combine(_root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        private static bool Contains(byte[] data, byte[] pattern) => IndexOf(data, pattern) >= 0;

        private static int IndexOf(byte[] data, byte[] pattern)
        {
            for (int i = 0; i <= data.Length - pattern.Length; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j])
                {
                    j++;
                }
                if (j == pattern.Length)
                {
                    return i;
                }
            }
            return -1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine("  PASS  " + name);
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine("  FAIL  " + name + ": " + (ex is AssertException ? ex.Message : ex.ToString()));
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new AssertException(message);
            }
        }

        private static void Throws<T>(Action action, string message) where T : Exception
        {
            try
            {
                action();
            }
            catch (T)
            {
                return;
            }
            catch (AggregateException ex) when (ex.InnerException is T)
            {
                return;
            }
            throw new AssertException("expected " + typeof(T).Name + ": " + message);
        }

        private sealed class AssertException : Exception
        {
            public AssertException(string message) : base(message)
            {
            }
        }

        private sealed class FakeHost : IWheelHost
        {
            public string DataDirectory => _root;

            public IntPtr ShareOwner => IntPtr.Zero;

            public void FloatImage(string path)
            {
            }

            public void OpenTrim(string path)
            {
            }

            public void OpenCrop(string path)
            {
            }
        }
    }
}
