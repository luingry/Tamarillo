using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Tamarillo.Core;
using Tamarillo.Jobs;
using Tamarillo.Native;
using Tamarillo.Operations;
using Tamarillo.Ui;

namespace Tamarillo.DevHost
{
    /// <summary>Renders every visual state to PNG (2x) so the design can be reviewed without clicking around.</summary>
    internal static class Snapshots
    {
        public static int Run(TamarilloModule module, string output)
        {
            Directory.CreateDirectory(output);
            TamarilloController controller = module.Controller;
            Pump(TimeSpan.FromMilliseconds(100));
            var detect = controller.RedetectAsync();
            while (!detect.IsCompleted)
            {
                Pump(TimeSpan.FromMilliseconds(50));
            }

            string samples = Path.Combine(Path.GetTempPath(), "tamarillo-snapshot-samples");
            Directory.CreateDirectory(samples);
            string photo = Path.Combine(samples, "praia.jpg");
            WriteSamplePhoto(photo);

            RadialWindow wheel = controller.WheelWindow;
            NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
            var screen = new NativeMethods.POINT { X = (int)(SystemParameters.PrimaryScreenWidth / 2), Y = (int)(SystemParameters.PrimaryScreenHeight / 2) };

            Brush desktop = new LinearGradientBrush(Color.FromRgb(0x3A, 0x4A, 0x5E), Color.FromRgb(0x8C, 0x9A, 0xA6), 45);
            desktop.Freeze();

            // Images: idle, hover, sub-ring
            FileSet images = FileSet.FromPaths(new[] { photo });
            wheel.ShowClick(images, MenuBuilder.Build(images, controller.Capabilities, controller), screen);
            Pump(TimeSpan.FromMilliseconds(900));
            Render(wheel.Stage, Path.Combine(output, "wheel-1-open.png"), desktop);

            wheel.SimulatePointer(wheel.Center + Polar(98, -90 + 2 * 45));
            Pump(TimeSpan.FromMilliseconds(500));
            Render(wheel.Stage, Path.Combine(output, "wheel-2-hover.png"), desktop);

            wheel.SimulatePointer(wheel.Center + Polar(98, -90));
            wheel.SimulateOpenGroup(0);
            Pump(TimeSpan.FromMilliseconds(200));
            wheel.SimulatePointer(wheel.Center + Polar(172, -90 + 30));
            Pump(TimeSpan.FromMilliseconds(600));
            Render(wheel.Stage, Path.Combine(output, "wheel-3-subring.png"), desktop);
            wheel.Dismiss(animated: false);

            Snapshot(wheel, controller, FileSet.Virtual(@"C:\v\clip.mp4", @"C:\v\b.mov"), screen, desktop, Path.Combine(output, "wheel-4-video.png"), 1);
            CompressSnapshot(wheel, controller, screen, desktop, Path.Combine(output, "wheel-7-third-ring.png"));
            SubRingSnapshot(wheel, controller, images, "rotate", screen, desktop, Path.Combine(output, "wheel-8-rotate.png"));
            SubRingSnapshot(wheel, controller, images, "more", screen, desktop, Path.Combine(output, "wheel-9-more.png"));
            Snapshot(wheel, controller, FileSet.Virtual(@"C:\docs\", @"C:\x\notes.txt"), screen, desktop, Path.Combine(output, "wheel-5-mixed.png"), 3);
            Snapshot(wheel, controller, FileSet.Virtual(@"C:\d\relatorio.pdf"), screen, desktop, Path.Combine(output, "wheel-6-pdf.png"), -1);

            SubRingSnapshot(wheel, controller, FileSet.Virtual(@"C:\v\clip.mp4"), "rotate", screen, desktop, Path.Combine(output, "wheel-10-video-rotate.png"));

            // Progress rings: running (hover buttons), unknown amount, done, failed
            MenuNode convert = MenuBuilder.Build(images, controller.Capabilities, controller)[0].Children[1];
            var running = new Job(convert, FileSet.Virtual(@"C:\f\a.heic", @"C:\f\b.heic", @"C:\f\c.heic"));
            running.Start();
            running.Report(0.42, "b.heic");
            var spinning = new Job(convert, images);
            spinning.Start();
            var done = new Job(convert, images);
            done.Start();
            var failed = new Job(convert, images);
            failed.Start();
            RingSnapshot(running, screen, desktop, Path.Combine(output, "ring-1-running.png"), hover: true, then: null);
            RingSnapshot(spinning, screen, desktop, Path.Combine(output, "ring-2-unknown.png"), hover: false, then: null);
            RingSnapshot(done, screen, desktop, Path.Combine(output, "ring-3-done.png"), hover: false,
                then: () => done.Complete(new OperationResult(new[] { Path.Combine(samples, "praia.png") })));
            RingSnapshot(failed, screen, desktop, Path.Combine(output, "ring-4-failed.png"), hover: false,
                then: () => failed.Fail("O Windows não consegue abrir esta imagem. Instale a extensão do formato na Microsoft Store."));

            // Corner badge (minimized job done)
            CompletionBadgeWindow badge = controller.BadgeWindow;
            badge.ShowFor(done, screen);
            Pump(TimeSpan.FromMilliseconds(700));
            Render(badge.Stage, Path.Combine(output, "badge.png"), desktop);
            badge.Hide();

            // Trim editor: two stretches, "+" on a gap, × on the hovered stretch
            var trim = new TrimWindow(photo, controller.Capabilities.Ffmpeg ?? "ffmpeg.exe");
            trim.ShowStatic();
            trim.SetDuration(95);
            trim.SetRanges(new[] { new Engines.TimeRange(6, 31), new Engines.TimeRange(52, 70) });
            trim.SetStills(new BitmapImage(new Uri(photo)));
            trim.HoverForSnapshot(82, 1);
            Pump(TimeSpan.FromMilliseconds(500));
            Render(trim, Path.Combine(output, "trim.png"), desktop);
            trim.Close();

            // Crop editor on a real image: loads it, 16:9 locked, area moved off-centre.
            var crop = new CropWindow(photo, controller.Capabilities.Ffmpeg, false);
            crop.ShowNear(screen);
            Pump(TimeSpan.FromMilliseconds(1500));
            crop.SetRatio(16.0 / 9);
            Rect whole = crop.AreaPixels;
            crop.SetArea(new Rect(whole.Width * 0.15, whole.Height * 0.2, whole.Width * 0.6, whole.Height * 0.6));
            Pump(TimeSpan.FromMilliseconds(500));
            Console.WriteLine($"Crop: area={crop.Area}");
            Render(crop, Path.Combine(output, "crop.png"), desktop);
            // Zoomed in around the area's corner (mouse wheel).
            crop.ZoomAt(new Point(200, 150), 2.4);
            Pump(TimeSpan.FromMilliseconds(300));
            Render(crop, Path.Combine(output, "crop-zoom.png"), desktop);
            crop.Close();

            // Trim editor on a real clip (ffmpeg makes it): probe, Media Foundation preview, film strip.
            if (controller.Capabilities.HasFfmpeg)
            {
                string clip = Path.Combine(samples, "clip.mp4");
                var maker = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(controller.Capabilities.Ffmpeg,
                    $"-hide_banner -nostdin -y -f lavfi -i testsrc2=size=640x360:rate=25:duration=12 -f lavfi -i sine=frequency=440:duration=12 -shortest -c:v libx264 -pix_fmt yuv420p -c:a aac \"{clip}\"")
                { UseShellExecute = false, CreateNoWindow = true });
                maker.WaitForExit();
                var real = new TrimWindow(clip, controller.Capabilities.Ffmpeg);
                real.ShowNear(screen);
                Pump(TimeSpan.FromMilliseconds(4000));
                real.SetRanges(new[] { new Engines.TimeRange(1, 5) });
                real.AddRangeAt(real.Duration * 0.8);
                Pump(TimeSpan.FromMilliseconds(800));
                Console.WriteLine($"Real trim: duration={real.Duration:0.00} ranges={string.Join(", ", real.Ranges)}");
                Render(real, Path.Combine(output, "trim-real.png"), desktop);

                // Loop check: two short stretches, played for longer than both together.
                real.SetRanges(new[] { new Engines.TimeRange(1, 2), new Engines.TimeRange(10, 11.95) });
                real.TogglePlay();
                var positions = new List<double>();
                for (int i = 0; i < 70; i++)
                {
                    Pump(TimeSpan.FromMilliseconds(100));
                    positions.Add(real.PlayerSeconds);
                }
                real.TogglePlay();
                int outside = positions.Skip(3).Count(t => !(t >= 0.95 && t <= 2.1) && !(t >= 9.95 && t <= 12.05));
                int wraps = positions.Zip(positions.Skip(1), (a, b) => b < a - 5 ? 1 : 0).Sum();
                Console.WriteLine($"Loop check: {wraps} wraps, {outside} samples outside the stretches; " + string.Join(" ", positions.Select(t => t.ToString("0.0"))));
                real.Close();

                // Phone portrait: landscape frames + rotation tag. The preview must stand upright like the strip.
                string phone = Path.Combine(samples, "phone.mp4");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(controller.Capabilities.Ffmpeg,
                    $"-hide_banner -nostdin -y -display_rotation 270 -i \"{clip}\" -c copy \"{phone}\"")
                { UseShellExecute = false, CreateNoWindow = true }).WaitForExit();
                var portrait = new TrimWindow(phone, controller.Capabilities.Ffmpeg);
                portrait.ShowNear(screen);
                Pump(TimeSpan.FromMilliseconds(4000));
                Render(portrait, Path.Combine(output, "trim-portrait.png"), desktop);
                portrait.Close();

                // Crop editor on the clip: Media Foundation preview with play/pause and the position bar.
                var videoCrop = new CropWindow(clip, controller.Capabilities.Ffmpeg, true);
                videoCrop.ShowNear(screen);
                Pump(TimeSpan.FromMilliseconds(4000));
                videoCrop.SetArea(new Rect(160, 60, 320, 240));
                Pump(TimeSpan.FromMilliseconds(500));
                Console.WriteLine($"Video crop: area={videoCrop.Area}");
                Render(videoCrop, Path.Combine(output, "crop-video.png"), desktop);
                videoCrop.Close();

                // Phone portrait crop: the preview must stand upright and fill the area like the still.
                var portraitCrop = new CropWindow(phone, controller.Capabilities.Ffmpeg, true);
                portraitCrop.ShowNear(screen);
                Pump(TimeSpan.FromMilliseconds(4000));
                Render(portraitCrop, Path.Combine(output, "crop-portrait.png"), desktop);
                portraitCrop.Close();
            }

            // Pages
            var window = new DevWindow(module, new DevContext(Path.GetTempPath(), Dispatcher.CurrentDispatcher));
            window.Show();
            Pump(TimeSpan.FromMilliseconds(1200));
            Render((FrameworkElement)window.Content, Path.Combine(output, "pages.png"), (Brush)Application.Current.FindResource("Brush.Canvas"));
            window.SettingsScroll.ScrollToVerticalOffset(window.SettingsScroll.ScrollableHeight * 0.5);
            Pump(TimeSpan.FromMilliseconds(300));
            Render((FrameworkElement)window.Content, Path.Combine(output, "pages-settings.png"), (Brush)Application.Current.FindResource("Brush.Canvas"));
            window.Close();

            Console.WriteLine("Snapshots written to " + output);
            return 0;
        }

        private static void Snapshot(RadialWindow wheel, TamarilloController controller, FileSet files, NativeMethods.POINT at, Brush background, string path, int hover)
        {
            IReadOnlyList<MenuNode> items = MenuBuilder.Build(files, controller.Capabilities, controller);
            wheel.ShowClick(files, items, at);
            Pump(TimeSpan.FromMilliseconds(700));
            if (hover >= 0 && hover < items.Count)
            {
                wheel.SimulatePointer(wheel.Center + Polar(98, -90 + hover * 360.0 / items.Count));
                Pump(TimeSpan.FromMilliseconds(400));
            }
            Render(wheel.Stage, path, background);
            wheel.Dismiss(animated: false);
        }

        /// <summary>Video wheel walked to Comprimir → Qualidade → 720p: all three rings open.</summary>
        private static void CompressSnapshot(RadialWindow wheel, TamarilloController controller, NativeMethods.POINT at, Brush background, string path)
        {
            FileSet files = FileSet.Virtual(@"C:\v\clip.mp4");
            IReadOnlyList<MenuNode> items = MenuBuilder.Build(files, controller.Capabilities, controller);
            int top = items.ToList().FindIndex(n => n.Id == "compress");
            if (top < 0)
            {
                return;
            }
            wheel.ShowClick(files, items, at);
            Pump(TimeSpan.FromMilliseconds(700));
            double groupAngle = RadialGeometry.SlotCenter(top, items.Count);
            wheel.SimulatePointer(wheel.Center + Polar(98, groupAngle));
            Pump(TimeSpan.FromMilliseconds(200));
            double subAngle = RadialGeometry.SubItemCenter(groupAngle, 0, items[top].Children.Count, Theme.Number("Radial.SubItemAngle"));
            wheel.SimulatePointer(wheel.Center + Polar(172, subAngle));
            Pump(TimeSpan.FromMilliseconds(200));
            double leafAngle = RadialGeometry.SubItemCenter(subAngle, 2, items[top].Children[0].Children.Count, Theme.Number("Radial.ThirdItemAngle"));
            wheel.SimulatePointer(wheel.Center + Polar((Theme.Number("Radial.ThirdInner") + Theme.Number("Radial.ThirdOuter")) / 2, leafAngle));
            Pump(TimeSpan.FromMilliseconds(600));
            Render(wheel.Stage, path, background);
            wheel.Dismiss(animated: false);
        }

        /// <summary>Hovers group <paramref name="id"/> so its sub-ring (icons with labels) is open.</summary>
        private static void SubRingSnapshot(RadialWindow wheel, TamarilloController controller, FileSet files, string id, NativeMethods.POINT at, Brush background, string path)
        {
            IReadOnlyList<MenuNode> items = MenuBuilder.Build(files, controller.Capabilities, controller);
            int top = items.ToList().FindIndex(n => n.Id == id);
            if (top < 0)
            {
                return;
            }
            wheel.ShowClick(files, items, at);
            Pump(TimeSpan.FromMilliseconds(700));
            wheel.SimulatePointer(wheel.Center + Polar(98, RadialGeometry.SlotCenter(top, items.Count)));
            Pump(TimeSpan.FromMilliseconds(600));
            Render(wheel.Stage, path, background);
            wheel.Dismiss(animated: false);
        }

        private static void RingSnapshot(Job job, NativeMethods.POINT at, Brush background, string path, bool hover, Action then)
        {
            var ring = new ProgressRingWindow(job);
            ring.ShowAt(at);
            Pump(TimeSpan.FromMilliseconds(500));
            if (hover)
            {
                ring.ShowButtonsForSnapshot();
            }
            then?.Invoke();
            Pump(TimeSpan.FromMilliseconds(700));
            Render(ring.Stage, path, background);
            job.Cancel();
            ring.Close();
        }

        private static Vector Polar(double radius, double degrees)
        {
            double a = degrees * Math.PI / 180;
            return new Vector(radius * Math.Cos(a), radius * Math.Sin(a));
        }

        private static void Render(FrameworkElement element, string path, Brush background)
        {
            const double scale = 2;
            double width = Math.Max(1, element.ActualWidth), height = Math.Max(1, element.ActualHeight);
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(scale, scale));
                dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
                dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.Fill, Viewbox = new Rect(0, 0, width, height), ViewboxUnits = BrushMappingMode.Absolute }, null, new Rect(0, 0, width, height));
                dc.Pop();
            }
            var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path))
            {
                encoder.Save(stream);
            }
        }

        internal static void WriteSamplePhoto(string path)
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0xF6, 0xB2, 0x6B), Color.FromRgb(0x5B, 0x8F, 0xC9), 90), null, new Rect(0, 0, 640, 480));
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xE0, 0x9A)), null, new Point(420, 200), 70, 70);
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2E, 0x5E, 0x8C)), null, new Rect(0, 330, 640, 150));
            }
            var bitmap = new RenderTargetBitmap(640, 480, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path))
            {
                encoder.Save(stream);
            }
        }

        /// <summary>
        /// Trim playback check on a heavy clip (1080p, long GOP, or <paramref name="video"/>): drag the end handle in
        /// like a person would, press Play, and report where the player went and how long the drag's moves took.
        /// </summary>
        public static int TrimCheck(TamarilloModule module, string video)
        {
            TamarilloController controller = module.Controller;
            var detect = controller.RedetectAsync();
            while (!detect.IsCompleted)
            {
                Pump(TimeSpan.FromMilliseconds(50));
            }
            if (!controller.Capabilities.HasFfmpeg)
            {
                Console.WriteLine("Trim check: no ffmpeg");
                return 1;
            }
            if (string.IsNullOrEmpty(video))
            {
                string samples = Path.Combine(Path.GetTempPath(), "tamarillo-snapshot-samples");
                Directory.CreateDirectory(samples);
                video = Path.Combine(samples, "heavy.mp4");
                if (!File.Exists(video))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(controller.Capabilities.Ffmpeg,
                        $"-hide_banner -nostdin -y -f lavfi -i testsrc2=size=1920x1080:rate=30:duration=30 -f lavfi -i sine=frequency=440:duration=30 -shortest -c:v libx264 -preset veryfast -g 300 -pix_fmt yuv420p -c:a aac \"{video}\"")
                    { UseShellExecute = false, CreateNoWindow = true }).WaitForExit();
                }
            }
            var screen = new NativeMethods.POINT { X = (int)(SystemParameters.PrimaryScreenWidth / 2), Y = (int)(SystemParameters.PrimaryScreenHeight / 2) };
            var trim = new TrimWindow(video, controller.Capabilities.Ffmpeg);
            trim.ShowNear(screen);
            WaitReady(trim);
            double d = trim.Duration;
            Console.WriteLine($"Trim check: {video} duration={d:0.00}");

            // Drag the end handle from the end to 40% and the start handle to 20%, 60 moves each, ~16 ms apart.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double worst = 0;
            for (int i = 0; i <= 60; i++)
            {
                var step = System.Diagnostics.Stopwatch.StartNew();
                trim.DragHandleForTest(true, d - (d * 0.6) * i / 60);
                Pump(TimeSpan.FromMilliseconds(16));
                worst = Math.Max(worst, step.Elapsed.TotalMilliseconds);
            }
            for (int i = 0; i <= 60; i++)
            {
                var step = System.Diagnostics.Stopwatch.StartNew();
                trim.DragHandleForTest(false, d * 0.2 * i / 60);
                Pump(TimeSpan.FromMilliseconds(16));
                worst = Math.Max(worst, step.Elapsed.TotalMilliseconds);
            }
            trim.DragHandleForTest(null, 0);
            Console.WriteLine($"Drag: 122 moves in {watch.ElapsedMilliseconds} ms, slowest move {worst:0} ms (ideal ~16); ranges={string.Join(", ", trim.Ranges)}");
            Pump(TimeSpan.FromMilliseconds(500));

            Engines.TimeRange kept = trim.Ranges[0];
            trim.TogglePlay();
            var positions = new List<double>();
            var frames = new List<long>();
            for (int i = 0; i < 100; i++)
            {
                Pump(TimeSpan.FromMilliseconds(100));
                positions.Add(trim.PlayerSeconds);
                if (i % 5 == 0)
                {
                    frames.Add(PictureHash(trim.Stage));
                }
            }
            trim.TogglePlay();
            Console.WriteLine($"Picture: {frames.Distinct().Count()} distinct of {frames.Count} samples");
            int outside = positions.Skip(5).Count(t => t < kept.Start - 0.1 || t > kept.End + 0.15);
            int wraps = positions.Zip(positions.Skip(1), (a, b) => b < a - 1 ? 1 : 0).Sum();
            double advanced = positions.Zip(positions.Skip(1), (a, b) => b > a ? b - a : 0).Sum();
            Console.WriteLine($"Play: {wraps} wraps, {outside} samples outside, {advanced:0.0} s played in 10 s; " + string.Join(" ", positions.Select(t => t.ToString("0.0"))));
            trim.Close();

            // The same with the real mouse (SendInput): drag the end handle in, then click Play.
            var mouse = new TrimWindow(video, controller.Capabilities.Ffmpeg);
            mouse.ShowNear(screen);
            WaitReady(mouse);
            mouse.Activate();
            Point right = mouse.StripPointForTest(mouse.Duration - 0.05);
            Point target = mouse.StripPointForTest(mouse.Duration * 0.4);
            MouseTo(right);
            Pump(TimeSpan.FromMilliseconds(150));
            MouseButton(true);
            for (int i = 1; i <= 30; i++)
            {
                MouseTo(new Point(right.X + (target.X - right.X) * i / 30, right.Y));
                Pump(TimeSpan.FromMilliseconds(16));
            }
            MouseButton(false);
            Pump(TimeSpan.FromMilliseconds(400));
            Console.WriteLine($"Mouse drag: ranges={string.Join(", ", mouse.Ranges)}");
            {
                var under = new System.Text.StringBuilder(256);
                IntPtr hit = WindowFromPoint(new NativeMethods.POINT { X = (int)right.X, Y = (int)right.Y });
                GetWindowText(hit, under, 256);
                Console.WriteLine($"  under the strip: hwnd {hit} '{under}', editor hwnd {new System.Windows.Interop.WindowInteropHelper(mouse).Handle}, foreground {GetForegroundWindow()}");
            }
            foreach (string name in new[] { "play", "remove" })
            {
                Point button = mouse.ButtonPointForTest(name);
                Console.WriteLine($"  {name} button at {button}");
            }
            MouseTo(mouse.ButtonPointForTest("play"));
            Pump(TimeSpan.FromMilliseconds(200));
            MouseButton(true);
            Pump(TimeSpan.FromMilliseconds(60));
            MouseButton(false);
            var seen = new List<double>();
            for (int i = 0; i < 40; i++)
            {
                Pump(TimeSpan.FromMilliseconds(100));
                seen.Add(mouse.PlayerSeconds);
            }
            Console.WriteLine("Mouse play: " + string.Join(" ", seen.Select(t => t.ToString("0.0"))));
            mouse.TogglePlay();

            // Mute: starts muted; a click on the speaker turns the sound on.
            Point speaker = mouse.ButtonPointForTest("mute");
            bool before = mouse.IsMuted;
            if (!double.IsNaN(speaker.X))
            {
                MouseTo(speaker);
                Pump(TimeSpan.FromMilliseconds(150));
                MouseButton(true);
                Pump(TimeSpan.FromMilliseconds(60));
                MouseButton(false);
                Pump(TimeSpan.FromMilliseconds(150));
            }
            Console.WriteLine($"Mute: starts muted={before}, after click muted={mouse.IsMuted}, button {(double.IsNaN(speaker.X) ? "hidden" : "shown")}");

            // Remove: two stretches; hover the first, go to its ×, click it.
            mouse.SetRanges(new[] { new Engines.TimeRange(d * 0.1, d * 0.3), new Engines.TimeRange(d * 0.6, d * 0.8) });
            Pump(TimeSpan.FromMilliseconds(100));
            MouseTo(mouse.StripPointForTest(d * 0.2));
            Pump(TimeSpan.FromMilliseconds(200));
            Point cross = mouse.ButtonPointForTest("remove");
            if (!double.IsNaN(cross.X))
            {
                Point from = mouse.StripPointForTest(d * 0.2);
                for (int i = 1; i <= 10; i++)
                {
                    MouseTo(new Point(from.X + (cross.X - from.X) * i / 10, from.Y + (cross.Y - from.Y) * i / 10));
                    Pump(TimeSpan.FromMilliseconds(20));
                }
                Pump(TimeSpan.FromMilliseconds(150));
                MouseButton(true);
                Pump(TimeSpan.FromMilliseconds(60));
                MouseButton(false);
                Pump(TimeSpan.FromMilliseconds(200));
            }
            Console.WriteLine($"Remove: × {(double.IsNaN(cross.X) ? "not shown" : "at " + cross)}; ranges now {string.Join(", ", mouse.Ranges)}");
            Render(mouse, Path.Combine(Path.GetTempPath(), "tamarillo-trim-check.png"), Brushes.SlateGray);
            mouse.Close();
            return 0;
        }

        private static void WaitReady(TrimWindow trim)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Pump(TimeSpan.FromMilliseconds(1500));
            while (!trim.PlayerReady && watch.Elapsed < TimeSpan.FromSeconds(90))
            {
                Pump(TimeSpan.FromMilliseconds(100));
            }
            Pump(TimeSpan.FromMilliseconds(1000));
            Console.WriteLine($"Player ready={trim.PlayerReady} after {watch.ElapsedMilliseconds - 1000} ms");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativeMethods.POINT point);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

        private static void MouseTo(Point screenPoint) => SetCursorPos((int)Math.Round(screenPoint.X), (int)Math.Round(screenPoint.Y));

        private static void MouseButton(bool down) => mouse_event(down ? 0x0002u : 0x0004u, 0, 0, 0, UIntPtr.Zero);

        private static long PictureHash(FrameworkElement element)
        {
            var bitmap = new RenderTargetBitmap((int)Math.Max(1, element.ActualWidth), (int)Math.Max(1, element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            int stride = bitmap.PixelWidth * 4;
            var pixels = new byte[stride * bitmap.PixelHeight];
            bitmap.CopyPixels(pixels, stride, 0);
            long hash = 17;
            for (int i = 0; i < pixels.Length; i += 97)
            {
                hash = hash * 31 + pixels[i];
            }
            return hash;
        }

        private static void Pump(TimeSpan duration)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = duration };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }
}
