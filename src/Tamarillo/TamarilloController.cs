using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwissTechKnife.Sdk;
using Tamarillo.Core;
using Tamarillo.Engines;
using Tamarillo.Input;
using Tamarillo.Jobs;
using Tamarillo.Native;
using Tamarillo.Operations;
using Tamarillo.Ui;

namespace Tamarillo
{
    /// <summary>
    /// Wires the pieces: keyboard hook → wheel → job runner → overlay. Owns the module's windows.
    /// UI-thread only, except the hook callbacks, which only marshal.
    /// </summary>
    /// <remarks>
    /// Idle footprint: one sleeping hook thread and two hidden windows (created at idle priority after start so
    /// the first wheel opens instantly). No timers, no polling, no file watchers.
    /// </remarks>
    public sealed class TamarilloController : IWheelHost, IDisposable
    {
        private const int HoldDelayMs = 140;

        private readonly IModuleContext _context;
        private readonly SettingsStore _settings;
        private readonly Dispatcher _dispatcher;
        private readonly KeyboardHook _hook = new KeyboardHook();
        private readonly JobRunner _jobs;
        private RadialWindow _wheel;
        private readonly List<ProgressRingWindow> _rings = new List<ProgressRingWindow>();
        private CompletionBadgeWindow _badge;
        private TrimWindow _trim;
        private CropWindow _crop;
        private readonly List<FloatWindow> _pinned = new List<FloatWindow>();
        private bool _disposed;
        private volatile Capabilities _capabilities = Capabilities.Baseline;
        private bool _started;
        private bool _chordHeld;
        private int _chordGeneration;

        public TamarilloController(IModuleContext context, SettingsStore settings)
        {
            _context = context;
            _settings = settings;
            _dispatcher = context.Dispatcher;
            _jobs = new JobRunner(_dispatcher, () => _settings.Current, () => _capabilities);
            _jobs.JobStarted += ShowRing;
            _jobs.InstantFinished += ShowRing;
            _hook.ChordDown += () => _dispatcher.BeginInvoke(new Action(OnChordDown), DispatcherPriority.Input);
            _hook.ChordUp += () => _dispatcher.BeginInvoke(new Action(OnChordUp), DispatcherPriority.Input);
            _hook.Navigation += key => _dispatcher.BeginInvoke(new Action(() => _wheel?.Navigate(key)), DispatcherPriority.Input);
            _settings.Changed += OnSettingsChanged;
        }

        /// <summary>Hook state or capabilities changed (pages refresh their status).</summary>
        public event Action StatusChanged;

        public Capabilities Capabilities => _capabilities;

        public bool IsDetecting { get; private set; }

        public bool HookActive => _hook.IsRunning;

        public SettingsStore Settings => _settings;

        public string DataDirectory => _context.DataDirectory;

        public IntPtr ShareOwner => Wheel.Handle;

        internal RadialWindow WheelWindow => Wheel;

        /// <summary>Progress rings on screen or minimized (snapshots, tests).</summary>
        internal IReadOnlyList<ProgressRingWindow> Rings => _rings;

        internal CompletionBadgeWindow BadgeWindow => Badge;

        private RadialWindow Wheel
        {
            get
            {
                if (_wheel == null)
                {
                    _wheel = new RadialWindow
                    {
                        MenuProvider = files => MenuBuilder.Build(files, _capabilities, this, _settings.Current.HiddenItems),
                        ThumbnailProvider = path => ShellThumbnail.GetAsync(path, 192),
                    };
                    _wheel.Committed += (node, files) => _jobs.Run(node, files, _wheel.Origin);
                    _wheel.ModeChanged += () => _hook.CaptureNavigation = _wheel.WantsKeyboard;
                }
                return _wheel;
            }
        }

        private CompletionBadgeWindow Badge => _badge ?? (_badge = new CompletionBadgeWindow());

        public void Start()
        {
            if (_started)
            {
                return;
            }
            _started = true;
            _hook.Shortcut = _settings.Current.Shortcut;
            if (!_hook.Start())
            {
                _context.Log.Error("Keyboard hook could not be installed");
                _context.Notify("O Tamarillo não conseguiu registrar o atalho de teclado.", NotificationKind.Error);
            }
            // Warm the wheel when the app is idle, so the first one is instant.
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_started)
                {
                    _ = Wheel;
                }
            }), DispatcherPriority.ApplicationIdle);
            _ = DetectAsync(delay: TimeSpan.FromSeconds(2));
            StatusChanged?.Invoke();
        }

        public void Stop()
        {
            if (!_started)
            {
                return;
            }
            _started = false;
            _hook.Stop();
            _wheel?.Dismiss(animated: false);
            StatusChanged?.Invoke();
        }

        public void Dispose()
        {
            _disposed = true;
            Stop();
            _settings.Changed -= OnSettingsChanged;
            _hook.Dispose();
            _wheel?.Close();
            foreach (ProgressRingWindow ring in _rings.ToList())
            {
                ring.Job.Cancel();
                ring.Close();
            }
            _rings.Clear();
            _trim?.Close();
            _badge?.Close();
            _wheel = null;
            _badge = null;
            _trim = null;
            _crop?.Close();
            _crop = null;
            foreach (FloatWindow pinned in _pinned.ToList())
            {
                pinned.Close();
            }
        }

        // ═══ Progress ═══

        /// <summary>A ring for <paramref name="job"/> where the wheel was opened, nudged aside from rings already there.</summary>
        private void ShowRing(Job job)
        {
            var ring = new ProgressRingWindow(job);
            ring.Gone += r => _rings.Remove(r);
            ring.CompletedWhileMinimized += r => Badge.ShowFor(r.Job, r.Anchor);
            ring.ShowAt(FreeSpot(job.Anchor));
            _rings.Add(ring);
        }

        private NativeMethods.POINT FreeSpot(NativeMethods.POINT anchor)
        {
            NativeMethods.GetMonitorAt(anchor, out _, out double scale);
            int step = (int)Math.Round((Theme.Number("Ring.Size") + 12) * scale);
            for (int tries = 0; tries < 12; tries++)
            {
                NativeMethods.POINT probe = anchor;
                if (!_rings.Any(r => !r.IsMinimized && Math.Abs(r.Anchor.X - probe.X) < step && Math.Abs(r.Anchor.Y - probe.Y) < step))
                {
                    break;
                }
                anchor.X += step;
            }
            return anchor;
        }


        /// <summary>Re-runs engine detection (settings page button, ffmpeg path change).</summary>
        public Task RedetectAsync() => DetectAsync(TimeSpan.Zero);

        private async Task DetectAsync(TimeSpan delay)
        {
            IsDetecting = true;
            StatusChanged?.Invoke();
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay).ConfigureAwait(true);
                }
                TamarilloSettings settings = _settings.Current;
                Capabilities detected = await Task.Run(() =>
                {
                    System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.BelowNormal;
                    try
                    {
                        return Capabilities.Detect(settings);
                    }
                    finally
                    {
                        System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Normal;
                    }
                }).ConfigureAwait(true);
                _capabilities = detected;
                _context.Log.Info("Capabilities: " + detected);
            }
            catch (Exception ex)
            {
                _context.Log.Error("Capability detection failed", ex);
            }
            finally
            {
                IsDetecting = false;
                StatusChanged?.Invoke();
            }
        }

        private void OnSettingsChanged(TamarilloSettings settings)
        {
            if (!_hook.Shortcut.SameAs(settings.Shortcut))
            {
                _hook.Shortcut = settings.Shortcut;
            }
            if (!string.Equals(settings.FfmpegPath ?? string.Empty, _lastFfmpeg ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                _lastFfmpeg = settings.FfmpegPath;
                _ = RedetectAsync();
            }
        }

        private string _lastFfmpeg;

        // ═══ Chord ═══

        private void OnChordDown()
        {
            _chordHeld = true;
            int generation = ++_chordGeneration;
            if (!_started || !_settings.Current.Enabled)
            {
                return;
            }
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
            {
                return;
            }
            bool dragging = NativeMethods.IsMouseButtonDown();
            _context.Log.Info(dragging ? "Chord during a drag: arming the wheel" : "Chord without a drag");
            if (dragging)
            {
                Wheel.Arm(cursor);
                return;
            }
            if (!_settings.Current.SelectionTrigger || Wheel.Mode != WheelMode.Hidden)
            {
                return;
            }
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            if (!ExplorerSelection.IsExplorer(foreground))
            {
                return;
            }
            _ = OpenForSelectionAsync(foreground, cursor, generation);
        }

        private async Task OpenForSelectionAsync(IntPtr foreground, NativeMethods.POINT cursor, int generation)
        {
            Task<IReadOnlyList<string>> selection = ExplorerSelection.GetAsync(foreground);
            // A short hold filters out chords used for something else.
            await Task.Delay(HoldDelayMs).ConfigureAwait(true);
            IReadOnlyList<string> paths = await selection.ConfigureAwait(true);
            if (!_chordHeld || generation != _chordGeneration || paths.Count == 0 || Wheel.Mode != WheelMode.Hidden)
            {
                return;
            }
            FileSet files = FileSet.FromPaths(paths);
            IReadOnlyList<MenuNode> items = MenuBuilder.Build(files, _capabilities, this, _settings.Current.HiddenItems);
            if (items.Count > 0)
            {
                NativeMethods.GetCursorPos(out cursor);
                Wheel.ShowHold(files, items, cursor);
            }
        }

        private void OnChordUp()
        {
            _chordHeld = false;
            _wheel?.OnChordReleased();
        }

        /// <summary>Opens the wheel for files dropped on the module page's try-it area (click to choose).</summary>
        public void ShowForFiles(IEnumerable<string> paths)
        {
            FileSet files = FileSet.FromPaths(paths);
            IReadOnlyList<MenuNode> items = MenuBuilder.Build(files, _capabilities, this, _settings.Current.HiddenItems);
            if (items.Count > 0 && NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
            {
                Wheel.ShowClick(files, items, cursor);
            }
        }

        // ═══ IWheelHost ═══

        /// <summary>Trim editor at the wheel's spot; its "Trim" runs the job, whose ring appears there too.</summary>
        public void OpenTrim(string path)
        {
            string ffmpeg = _capabilities.Ffmpeg;
            if (ffmpeg == null)
            {
                return;
            }
            _trim?.Close();
            NativeMethods.POINT anchor = Wheel.Origin;
            var editor = new TrimWindow(path, ffmpeg);
            editor.Trimmed += ranges => _jobs.Run(
                new MenuNode("trim", "Trim", "Recortar trechos do vídeo", "Icon.Trim", new VideoTrimOperation(ranges)),
                FileSet.FromPaths(new[] { path }),
                anchor);
            editor.Closed += (s, e) =>
            {
                if (_trim == editor)
                {
                    _trim = null;
                }
            };
            _trim = editor;
            editor.ShowNear(anchor);
        }

        /// <summary>Crop editor at the wheel's spot; its "Crop" runs the job, whose ring appears there too.</summary>
        public void OpenCrop(string path)
        {
            bool video = FileSet.FromPaths(new[] { path }).Kind == FileKind.Video;
            string ffmpeg = _capabilities.Ffmpeg;
            if (video && ffmpeg == null)
            {
                return;
            }
            _crop?.Close();
            NativeMethods.POINT anchor = Wheel.Origin;
            var editor = new CropWindow(path, ffmpeg, video);
            editor.Cropped += area => _jobs.Run(
                new MenuNode("crop", "Crop", video ? "Cortar uma área do vídeo" : "Cortar uma área da imagem", "Icon.Crop",
                    video ? (Operation)new VideoCropOperation(area) : new ImageCropOperation(area)),
                FileSet.FromPaths(new[] { path }),
                anchor);
            editor.Closed += (s, e) =>
            {
                if (_crop == editor)
                {
                    _crop = null;
                }
            };
            _crop = editor;
            editor.ShowNear(anchor);
        }

        public void FloatImage(string path)
        {
            StaWorker.Run(() => ImageEngine.Load(path, maxEdge: 2560).Bitmap).ContinueWith(task =>
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }
                    if (task.Status == TaskStatus.RanToCompletion)
                    {
                        Pin(new FloatWindow(task.Result, System.IO.Path.GetFileName(path)));
                    }
                    else
                    {
                        _context.Notify("Não foi possível abrir esta imagem.", NotificationKind.Error);
                    }
                }));
            }, TaskScheduler.Default);
        }

        /// <summary>Shows a pinned image; it stays until the user removes it or the module stops.</summary>
        internal void Pin(FloatWindow window)
        {
            _pinned.Add(window);
            window.Closed += (s, e) => _pinned.Remove(window);
            window.Show();
        }
    }
}
