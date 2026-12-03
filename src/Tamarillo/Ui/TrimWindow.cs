using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Tamarillo.Engines;
using Tamarillo.Native;

namespace Tamarillo.Ui
{
    /// <summary>
    /// Quick trim editor for one video. A preview on top (plays the kept stretches back to back, or shows the
    /// frame under the playhead when Windows cannot play the format); under it a film strip of frames with the
    /// kept stretches outlined in the accent and everything else dimmed. Drag a stretch's handles to change it,
    /// drag its body to move it, hover outside every stretch for a "+" that adds one there, hover a stretch for
    /// the × that removes it (when there is more than one). "Trim" keeps the stretches, joined in order.
    /// Frames come from ffmpeg in the background at below-normal priority; nothing runs once it closes.
    /// </summary>
    internal sealed class TrimWindow : Window
    {
        private const double MinLength = 0.3; // seconds

        private readonly string _path;
        private readonly string _ffmpeg;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly List<TimeRange> _ranges = new List<TimeRange>();
        private readonly double _stripWidth, _stripHeight, _handle, _plusSize;
        private readonly MediaElement _media;
        private readonly Image _frame;
        private readonly TextBlock _status;
        private readonly Button _play;
        private readonly IconView _playIcon;
        private readonly Button _mute;
        private readonly IconView _muteIcon;
        private readonly TextBlock _time;
        private readonly Image[] _thumbs;
        private readonly Canvas _overlay;
        private readonly Rectangle _playhead;
        private readonly Button _plus;
        private readonly Button _remove;
        private readonly Canvas _layer = new Canvas { IsHitTestVisible = false };
        private int _removeIndex = -1;
        private readonly TextBlock _summary;
        private readonly Button _trim;
        private readonly DispatcherTimer _clock;
        private readonly ScaleTransform _scale = new ScaleTransform(1, 1);

        private MediaInfo _info;
        private double _duration;
        private double _position;
        private bool _mediaOk;
        private bool _playing;
        private int _hoverRange = -1;
        private double _plusAt = -1;
        private Drag _drag;
        private CancellationTokenSource _frameRequest;
        private bool _closing;
        private readonly DispatcherTimer _seekTimer;
        private double _seekApplied = -1;
        private double _jumpTarget = -1;
        private int _jumpAt;
        private string _copyPath;
        private bool _onCopy;
        private bool _copying;
        private bool _resumeOnOpen;
        private Border _note;

        public TrimWindow(string path, string ffmpeg)
        {
            _path = path;
            _ffmpeg = ffmpeg;
            Resources.MergedDictionaries.Add(Theme.Resources);
            double width = Theme.Number("Trim.Width");
            _stripHeight = Theme.Number("Trim.StripHeight");
            _handle = Theme.Number("Trim.Handle");
            _plusSize = Theme.Number("Trim.PlusSize");
            const double padding = 14;
            _stripWidth = width - 2 * padding;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            ShowInTaskbar = false;
            Topmost = true;
            UseLayoutRounding = true;
            Title = "Trim";

            // ── Header ──
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = true };
            var close = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                ToolTip = "Fechar",
                Margin = new Thickness(8, -4, -4, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Content = new IconView { Icon = "Icon.Close", Width = 12, Height = 12, Foreground = Theme.Brush("Brush.Text.Tertiary") },
            };
            close.Click += (s, e) => CloseEditor();
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            var titles = new StackPanel();
            var heading = new StackPanel { Orientation = Orientation.Horizontal };
            heading.Children.Add(new IconView { Icon = "Icon.Trim", Width = 16, Height = 16, Foreground = Theme.Brush("Brush.Accent"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            heading.Children.Add(new TextBlock { Style = Theme.Get<Style>("Text.BodyStrong"), Text = "Trim" });
            titles.Children.Add(heading);
            titles.Children.Add(new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Text = System.IO.Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
            header.Children.Add(titles);

            // ── Preview ──
            _frame = new Image { Stretch = Stretch.Uniform };
            _media = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Close,
                ScrubbingEnabled = true,
                Stretch = Stretch.Uniform,
                Volume = 0.6,
                IsMuted = true, // sound starts off; the speaker button turns it on
                Opacity = 0,
            };
            _media.MediaOpened += OnMediaOpened;
            // A kept stretch that runs to the very end: the player stops there, so restart the loop by hand.
            _media.MediaEnded += (s, e) =>
            {
                if (_playing && _ranges.Count > 0)
                {
                    _media.Position = TimeSpan.FromSeconds(_ranges[0].Start);
                    _media.Play();
                }
            };
            _media.MediaFailed += (s, e) => PlayerUnusable("Windows cannot play it (" + e.ErrorException?.Message + ")");
            _seekTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(45) };
            _seekTimer.Tick += (s, e) => OnSeekTimer();
            _status = new TextBlock
            {
                Style = Theme.Get<Style>("Text.Caption"),
                Text = "Carregando…",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _playIcon = new IconView { Icon = "Icon.Play", Width = 14, Height = 14, Foreground = Theme.Brush("Brush.Text.Primary") };
            _play = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = 32,
                Height = 32,
                Background = Theme.Brush("Brush.Surface3"),
                ToolTip = "Reproduzir os trechos em loop (Espaço)",
                Visibility = Visibility.Collapsed,
                Content = _playIcon,
            };
            _play.Click += (s, e) => TogglePlay();
            _muteIcon = new IconView { Icon = "Icon.Muted", Width = 15, Height = 15, Foreground = Theme.Brush("Brush.Text.Primary") };
            _mute = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = 32,
                Height = 32,
                Margin = new Thickness(6, 0, 0, 0),
                Background = Theme.Brush("Brush.Surface3"),
                ToolTip = "Ativar o som (M)",
                Visibility = Visibility.Collapsed,
                Content = _muteIcon,
            };
            _mute.Click += (s, e) => ToggleMute();
            var controls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(10),
            };
            controls.Children.Add(_play);
            controls.Children.Add(_mute);
            _time = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Foreground = Theme.Brush("Brush.Text.Primary") };
            var timePill = new Border
            {
                Background = Theme.Brush("Brush.Surface3"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(10),
                Child = _time,
            };
            var previewGrid = new Grid();
            previewGrid.Children.Add(_status);
            previewGrid.Children.Add(_frame);
            previewGrid.Children.Add(_media);
            previewGrid.Children.Add(controls);
            previewGrid.Children.Add(timePill);
            _note = new Border
            {
                Background = Theme.Brush("Brush.Surface3"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(10),
                Visibility = Visibility.Collapsed,
                Child = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Foreground = Theme.Brush("Brush.Text.Primary"), Text = "Preparando a prévia…" },
            };
            previewGrid.Children.Add(_note);
            var preview = new Border
            {
                Height = Theme.Number("Trim.PreviewHeight"),
                Width = _stripWidth,
                Background = Theme.Brush("Brush.Canvas"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Md"),
                ClipToBounds = true,
                Child = previewGrid,
            };
            preview.MouseLeftButtonUp += (s, e) =>
            {
                if (!(e.OriginalSource is DependencyObject d) || !IsInButton(d))
                {
                    TogglePlay();
                }
            };

            // ── Film strip ──
            int frames = Math.Max(4, (int)Theme.Number("Trim.FrameCount"));
            _thumbs = new Image[frames];
            var strip = new UniformGrid { Rows = 1, Columns = frames };
            for (int i = 0; i < frames; i++)
            {
                _thumbs[i] = new Image { Stretch = Stretch.UniformToFill, Opacity = 0 };
                strip.Children.Add(new Border { Background = Theme.Brush("Brush.Surface3"), Child = _thumbs[i], ClipToBounds = true, Margin = new Thickness(i == 0 ? 0 : 0.5, 0, i == frames - 1 ? 0 : 0.5, 0) });
            }
            var stripFrame = new Border
            {
                CornerRadius = Theme.Get<CornerRadius>("Radius.Sm"),
                ClipToBounds = true,
                Child = strip,
                Width = _stripWidth,
                Height = _stripHeight,
            };
            _playhead = new Rectangle { Width = 2, Height = _stripHeight + 8, Fill = Theme.Brush("Brush.Text.Primary"), RadiusX = 1, RadiusY = 1, IsHitTestVisible = false };
            _plus = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = _plusSize,
                Height = _plusSize,
                Background = Theme.Brush("Brush.Accent"),
                ToolTip = "Adicionar trecho aqui",
                Visibility = Visibility.Collapsed,
                Effect = Theme.Get<Effect>("Elevation.Popup"),
                Content = new IconView { Icon = "Icon.Plus", Width = 14, Height = 14, StrokeThickness = 2.2, Foreground = Theme.Brush("Brush.OnAccent") },
            };
            _plus.Click += (s, e) => AddRangeAt(_plusAt);
            _remove = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = Theme.Number("Trim.RemoveSize"),
                Height = Theme.Number("Trim.RemoveSize"),
                Background = Theme.Brush("Brush.Surface3"),
                ToolTip = "Remover este trecho",
                Visibility = Visibility.Collapsed,
                Content = new IconView { Icon = "Icon.Close", Width = 9, Height = 9, StrokeThickness = 2.2, Foreground = Theme.Brush("Brush.Text.Secondary") },
            };
            _remove.Click += (s, e) => RemoveRange(_removeIndex);
            // Persistent children: the buttons must survive redraws, or a click in progress loses its capture.
            _overlay = new Canvas { Width = _stripWidth, Height = _stripHeight, Background = Brushes.Transparent, ClipToBounds = false, Cursor = Cursors.Arrow };
            _overlay.Children.Add(_layer);
            _overlay.Children.Add(_playhead);
            _overlay.Children.Add(_plus);
            _overlay.Children.Add(_remove);
            _overlay.MouseMove += OnStripMove;
            _overlay.MouseLeave += (s, e) =>
            {
                if (_drag == null && !_remove.IsMouseOver && !_plus.IsMouseOver)
                {
                    _hoverRange = -1;
                    _plusAt = -1;
                    Redraw();
                }
            };
            _overlay.MouseLeftButtonDown += OnStripDown;
            _overlay.MouseLeftButtonUp += OnStripUp;
            _overlay.LostMouseCapture += (s, e) => _drag = null;
            // Room above the strip for the × and under it for each stretch's length.
            var stripHost = new Grid { Margin = new Thickness(0, 14, 0, Theme.Number("Trim.LabelGap")) };
            stripHost.Children.Add(stripFrame);
            stripHost.Children.Add(_overlay);

            // ── Footer ──
            _summary = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), VerticalAlignment = VerticalAlignment.Center };
            var cancel = new Button { Content = "Cancelar", Margin = new Thickness(0, 0, 8, 0), MinWidth = 88 };
            ApplyHostStyle(cancel, "Button.Secondary");
            cancel.Click += (s, e) => CloseEditor();
            _trim = new Button { Content = "Trim", MinWidth = 88, IsEnabled = false, ToolTip = "Extrai os trechos marcados e junta em um MP4" };
            ApplyHostStyle(_trim, "Button.Primary");
            _trim.Click += (s, e) => Commit();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(cancel);
            buttons.Children.Add(_trim);
            var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Right);
            footer.Children.Add(buttons);
            footer.Children.Add(_summary);

            var body = new StackPanel { Width = _stripWidth };
            body.Children.Add(header);
            body.Children.Add(preview);
            body.Children.Add(stripHost);
            body.Children.Add(footer);
            var card = new Border
            {
                Style = Theme.Get<Style>("Tama.Card"),
                Padding = new Thickness(padding),
                Margin = new Thickness(22, 16, 22, 28),
                Child = body,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _scale,
                Opacity = 0,
            };
            card.PreviewMouseLeftButtonDown += OnCardMouseDown;
            Content = card;

            _clock = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _clock.Tick += (s, e) => OnClock();
            PreviewKeyDown += OnKey;
            Closed += (s, e) => Cleanup();
            UpdateSummary();
        }

        /// <summary>The user chose the stretches: run the trim (ranges sorted, non-overlapping).</summary>
        public event Action<IReadOnlyList<TimeRange>> Trimmed;

        internal IReadOnlyList<TimeRange> Ranges => _ranges;

        internal double Duration => _duration;

        /// <summary>Dev/test hook: where the preview player is, in seconds.</summary>
        internal double PlayerSeconds => _media.Position.TotalSeconds;

        /// <summary>Opens centred on <paramref name="near"/> (physical pixels), on that monitor.</summary>
        public void ShowNear(NativeMethods.POINT near)
        {
            IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
            Show();
            UpdateLayout();
            Matrix toDevice = HwndSource.FromHwnd(hwnd)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            int width = (int)Math.Round(ActualWidth * toDevice.M11);
            int height = (int)Math.Round(ActualHeight * toDevice.M22);
            NativeMethods.GetMonitorAt(near, out NativeMethods.RECT work, out _);
            int x = Math.Max(work.Left, Math.Min(near.X - width / 2, work.Right - width));
            int y = Math.Max(work.Top, Math.Min(near.Y - height / 2, work.Bottom - height));
            NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0, NativeMethods.SWP_NOSIZE);
            Activate();

            var card = (FrameworkElement)Content;
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Theme.Duration("Motion.Normal")));
            var pop = new DoubleAnimation(0.94, 1, Theme.Duration("Motion.Overlay.In")) { EasingFunction = Theme.Ease("Ease.Emphasized") };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            // From a dispatcher callback, so every await resumes on the UI thread whoever called ShowNear.
            Dispatcher.BeginInvoke(new Action(() => _ = LoadAsync()), DispatcherPriority.Background);
        }

        // ═══ Loading ═══

        private async Task LoadAsync()
        {
            CancellationToken token = _cancel.Token;
            MediaInfo info;
            try
            {
                info = await FfmpegEngine.ProbeAsync(_ffmpeg, _path, token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Trim probe failed: " + ex.Message);
                info = new MediaInfo();
            }
            if (_closing)
            {
                return;
            }
            if (!info.HasVideo || info.Duration <= 0)
            {
                _status.Text = "Não foi possível ler este vídeo.";
                return;
            }
            SetDuration(info.Duration);
            _info = info;
            if (NeedsPreviewCopy(info))
            {
                // Windows would play it slowly or not at all (HEVC, 4K, VP9…): ffmpeg frames until the light copy is ready.
                StartPreviewCopy();
            }
            else
            {
                OpenPlayer(_path);
            }
            RequestFrame(0);
            await LoadThumbnailsAsync(token).ConfigureAwait(true);
        }

        private const double MaxCopySeconds = 20 * 60;

        /// <summary>
        /// Whether the preview should play a light copy instead of the file: anything but H.264 up to 1080p is slow
        /// for Windows' player to seek (a stretch would freeze a second or two at every jump) or not playable at all.
        /// Very long videos keep the original: the copy would take too long to make.
        /// </summary>
        internal static bool NeedsPreviewCopy(MediaInfo info)
        {
            if (info == null || !info.HasVideo || info.Duration > MaxCopySeconds)
            {
                return false;
            }
            return !string.Equals(info.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase) || Math.Max(info.Width, info.Height) > 1920;
        }

        private void OpenPlayer(string source)
        {
            _media.Source = new Uri(source);
            _media.Play();
            _media.Pause();
        }

        /// <summary>The player cannot show this file: ffmpeg frames now, and a light copy to play when it is ready.</summary>
        private void PlayerUnusable(string reason)
        {
            if (_closing)
            {
                return;
            }
            Core.Diagnostics.Log?.Info("Trim preview: " + reason + (_onCopy ? string.Empty : "; making a preview copy"));
            _resumeOnOpen = _playing;
            if (_playing)
            {
                Pause();
            }
            _mediaOk = false;
            _media.Opacity = 0;
            _frame.Opacity = 1;
            _play.Visibility = Visibility.Collapsed;
            _mute.Visibility = Visibility.Collapsed;
            RequestFrame(_position);
            if (!_onCopy)
            {
                try
                {
                    _media.Close();
                }
                catch (InvalidOperationException)
                {
                }
                StartPreviewCopy();
            }
        }

        private async void StartPreviewCopy()
        {
            if (_copying || _onCopy || _info == null || _info.Duration > MaxCopySeconds || _closing)
            {
                return;
            }
            _copying = true;
            _note.Visibility = Visibility.Visible;
            string copy = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "~tamarillo-preview-" + Guid.NewGuid().ToString("N") + ".mp4");
            int height = (int)Math.Round(Theme.Number("Trim.PreviewHeight") * 1.8 / 2) * 2;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            bool made = false;
            try
            {
                made = await FfmpegEngine.PreviewCopyAsync(_ffmpeg, _path, copy, height, _cancel.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Trim preview copy failed: " + ex.Message);
            }
            _copying = false;
            _note.Visibility = Visibility.Collapsed;
            if (!made || _closing)
            {
                DeleteCopy(copy);
                return;
            }
            Core.Diagnostics.Log?.Info($"Trim preview copy ready in {watch.ElapsedMilliseconds} ms");
            _copyPath = copy;
            _onCopy = true;
            OpenPlayer(copy);
        }

        private static void DeleteCopy(string copy)
        {
            if (string.IsNullOrEmpty(copy))
            {
                return;
            }
            // The player lets go of the file a moment after it closes.
            Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        File.Delete(copy);
                        return;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                    await Task.Delay(500).ConfigureAwait(false);
                }
            });
        }

        /// <summary>Sets the length and starts with the whole video kept.</summary>
        internal void SetDuration(double seconds)
        {
            _duration = seconds;
            _ranges.Clear();
            _ranges.Add(new TimeRange(0, seconds));
            _position = 0;
            Redraw();
            UpdateSummary();
        }

        private async Task LoadThumbnailsAsync(CancellationToken token)
        {
            int count = _thumbs.Length;
            int height = (int)Math.Round(_stripHeight * 2);
            var order = Enumerable.Range(0, count).ToList();
            // Two at a time: quick to fill, still light.
            var running = new List<Task>();
            foreach (int index in order)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }
                running.Add(LoadThumbnailAsync(index, (index + 0.5) * _duration / count, height, token));
                if (running.Count == 2)
                {
                    Task finished = await Task.WhenAny(running).ConfigureAwait(true);
                    running.Remove(finished);
                }
            }
            try
            {
                await Task.WhenAll(running).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task LoadThumbnailAsync(int index, double seconds, int height, CancellationToken token)
        {
            try
            {
                byte[] jpeg = await FfmpegEngine.FrameAsync(_ffmpeg, _path, seconds, height, token).ConfigureAwait(true);
                BitmapSource bitmap = Decode(jpeg);
                if (bitmap == null || _closing)
                {
                    return;
                }
                _thumbs[index].Source = bitmap;
                _thumbs[index].BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Theme.Duration("Motion.Normal")));
                if (!_mediaOk && _frame.Source == null)
                {
                    _frame.Source = bitmap;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Trim frame failed: " + ex.Message);
            }
        }

        private static BitmapSource Decode(byte[] jpeg)
        {
            if (jpeg == null || jpeg.Length == 0)
            {
                return null;
            }
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg);
            image.EndInit();
            image.Freeze();
            return image;
        }

        /// <summary>Preview without Media Foundation: the frame under the playhead from ffmpeg, latest request wins.</summary>
        private void RequestFrame(double seconds)
        {
            if (_mediaOk || _duration <= 0 || _closing)
            {
                return;
            }
            _frameRequest?.Cancel();
            if (_drag != null)
            {
                // While dragging, the nearest film-strip frame shows at once; the exact one follows when the mouse rests.
                int index = Math.Max(0, Math.Min(_thumbs.Length - 1, (int)(seconds / _duration * _thumbs.Length)));
                if (_thumbs[index].Source != null)
                {
                    _frame.Source = _thumbs[index].Source;
                    _status.Visibility = Visibility.Collapsed;
                }
            }
            var request = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            _frameRequest = request;
            _ = LoadFrameAsync(seconds, request);
        }

        private async Task LoadFrameAsync(double seconds, CancellationTokenSource request)
        {
            try
            {
                await Task.Delay(60, request.Token).ConfigureAwait(true); // drags fire many moves: settle first
                byte[] jpeg = await FfmpegEngine.FrameAsync(_ffmpeg, _path, Math.Min(seconds, Math.Max(0, _duration - 0.05)), 360, request.Token).ConfigureAwait(true);
                if (request == _frameRequest && !_closing)
                {
                    BitmapSource bitmap = Decode(jpeg);
                    if (bitmap != null)
                    {
                        _frame.Source = bitmap;
                        _status.Visibility = Visibility.Collapsed;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Trim preview frame failed: " + ex.Message);
            }
        }

        private void OnMediaOpened(object sender, RoutedEventArgs e)
        {
            if (_closing)
            {
                return;
            }
            if (!_media.HasVideo)
            {
                PlayerUnusable("Windows opens it without a picture (codec missing)");
                return;
            }
            _mediaOk = true;
            _frameRequest?.Cancel();
            // The copy is made upright by ffmpeg; the original may carry a phone's rotation the player ignores.
            int turn = _onCopy ? 0 : PreviewRotation(_info, _media.NaturalVideoWidth, _media.NaturalVideoHeight);
            _media.LayoutTransform = turn == 0 ? Transform.Identity : new RotateTransform(turn);
            _status.Visibility = Visibility.Collapsed;
            _media.Opacity = 1;
            _frame.Opacity = 0;
            _play.Visibility = Visibility.Visible;
            _mute.Visibility = _media.HasAudio ? Visibility.Visible : Visibility.Collapsed;
            _seekApplied = -1;
            SeekPlayer(_position);
            if (_resumeOnOpen)
            {
                _resumeOnOpen = false;
                TogglePlay();
            }
        }

        /// <summary>
        /// The turn the preview needs to stand upright. WPF's player ignores the rotation phones store in the
        /// file (the film strip, from ffmpeg, already applies it); a quarter turn is only added when the player's
        /// frames are not already in the upright orientation, so a player that does honour it is never turned twice.
        /// </summary>
        internal static int PreviewRotation(MediaInfo info, int naturalWidth, int naturalHeight)
        {
            if (info == null || info.Rotation == 0)
            {
                return 0;
            }
            if (info.Rotation == 180)
            {
                return 180;
            }
            bool uprightIsPortrait = info.Height > info.Width;
            bool playerIsPortrait = naturalHeight > naturalWidth;
            return naturalWidth > 0 && naturalHeight > 0 && uprightIsPortrait == playerIsPortrait ? 0 : info.Rotation;
        }

        // ═══ Playback ═══

        internal void TogglePlay()
        {
            if (_ranges.Count == 0)
            {
                return;
            }
            if (!_mediaOk)
            {
                // Still preparing the light copy: play as soon as it opens.
                _resumeOnOpen = _copying && !_resumeOnOpen;
                return;
            }
            if (_playing)
            {
                Pause();
                return;
            }
            // Start inside a kept stretch: from the playhead if it is in one (from that stretch's start when the
            // playhead sits on its end, as after dragging the end handle), else from the next one, or the first.
            int index = _ranges.FindIndex(r => r.Contains(_position));
            double from;
            if (index >= 0)
            {
                from = _ranges[index].End - _position > 0.1 ? _position : _ranges[index].Start;
            }
            else
            {
                from = _ranges[NextRange(_position)].Start;
            }
            _seekTimer.Stop();
            _position = from;
            _media.Position = TimeSpan.FromSeconds(from);
            _seekApplied = from;
            MarkJump(from);
            PlaceHeadAndTime();
            _playing = true;
            _playIcon.Icon = "Icon.Pause";
            _play.ToolTip = "Pausar (Espaço)";
            _media.Play();
            _clock.Start();
        }

        /// <summary>Sound starts off (a quiet look at the cuts); the speaker button or M turns it on and off.</summary>
        internal void ToggleMute()
        {
            if (_mute.Visibility != Visibility.Visible)
            {
                return;
            }
            _media.IsMuted = !_media.IsMuted;
            _muteIcon.Icon = _media.IsMuted ? "Icon.Muted" : "Icon.Volume";
            _mute.ToolTip = _media.IsMuted ? "Ativar o som (M)" : "Desativar o som (M)";
        }

        internal bool IsMuted => _media.IsMuted;

        /// <summary>Dev/test hook: the player shows the video (the file or its light copy).</summary>
        internal bool PlayerReady => _mediaOk;

        private void Pause()
        {
            _playing = false;
            _clock.Stop();
            _media.Pause();
            _playIcon.Icon = "Icon.Play";
            _play.ToolTip = "Reproduzir os trechos em loop (Espaço)";
        }

        /// <summary>
        /// While playing: follow the video and jump over what will be cut, so the preview is the result; after the
        /// last kept stretch it loops back to the first, until paused. Right after a jump the player may still
        /// report where it was, so readings are ignored until it gets there (or a moment passes).
        /// </summary>
        private void OnClock()
        {
            if (_ranges.Count == 0)
            {
                Pause();
                return;
            }
            double now = _media.Position.TotalSeconds;
            if (_jumpTarget >= 0)
            {
                bool arrived = now >= _jumpTarget - 0.05 && now <= _jumpTarget + 1.5;
                if (!arrived && unchecked(Environment.TickCount - _jumpAt) < 700)
                {
                    return;
                }
                _jumpTarget = -1;
            }
            int current = _ranges.FindIndex(r => now >= r.Start - 0.05 && now < r.End - 0.04);
            if (current < 0)
            {
                double start = _ranges[NextRange(now)].Start;
                _media.Position = TimeSpan.FromSeconds(start);
                MarkJump(start);
                now = start;
            }
            _position = now;
            PlaceHeadAndTime();
        }

        private void MarkJump(double target)
        {
            _jumpTarget = target;
            _jumpAt = Environment.TickCount;
        }

        /// <summary>The kept stretch playback goes to from <paramref name="seconds"/>: the next one, or the first after the last (loop).</summary>
        internal int NextRange(double seconds)
        {
            int next = _ranges.FindIndex(r => r.Start > seconds + 0.01);
            return next < 0 ? 0 : next;
        }

        private void Seek(double seconds)
        {
            _position = Math.Max(0, Math.Min(_duration, seconds));
            if (_mediaOk)
            {
                SeekPlayer(_position);
            }
            else
            {
                RequestFrame(_position);
            }
            PlaceHeadAndTime();
        }

        /// <summary>
        /// Moves the paused player, at most one seek per tick: a drag fires a move every few milliseconds and each
        /// seek makes the decoder work from the last keyframe, so queuing them all makes the preview lag behind the
        /// mouse. The latest position wins; the timer stops as soon as the player has caught up.
        /// </summary>
        private void SeekPlayer(double seconds)
        {
            if (_seekTimer.IsEnabled)
            {
                return; // the tick applies the latest _position
            }
            _media.Position = TimeSpan.FromSeconds(seconds);
            _seekApplied = seconds;
            _seekTimer.Start();
        }

        private void OnSeekTimer()
        {
            if (_closing || !_mediaOk || Math.Abs(_seekApplied - _position) < 0.001)
            {
                _seekTimer.Stop();
                return;
            }
            _media.Position = TimeSpan.FromSeconds(_position);
            _seekApplied = _position;
        }

        // ═══ Strip interaction ═══

        private enum Part
        {
            Gap,
            Start,
            End,
            Body,
        }

        private sealed class Drag
        {
            public Part Part;
            public int Index;
            public double GrabTime;
            public TimeRange Original;
            public bool Moved;
            public Point Down;
        }

        private double TimeAt(double x) => _duration <= 0 ? 0 : Math.Max(0, Math.Min(_duration, x / _stripWidth * _duration));

        private double XAt(double seconds) => _duration <= 0 ? 0 : seconds / _duration * _stripWidth;

        /// <summary>What is under <paramref name="x"/>: a handle (inside the stretch's edge), its body, or a gap.</summary>
        private Part HitAt(double x, out int index)
        {
            for (int i = 0; i < _ranges.Count; i++)
            {
                double left = XAt(_ranges[i].Start), right = XAt(_ranges[i].End);
                if (x < left - 2 || x > right + 2)
                {
                    continue;
                }
                index = i;
                double handle = Math.Min(_handle + 2, (right - left) / 2);
                if (x <= left + handle)
                {
                    return Part.Start;
                }
                if (x >= right - handle)
                {
                    return Part.End;
                }
                return Part.Body;
            }
            index = -1;
            return Part.Gap;
        }

        private void OnStripMove(object sender, MouseEventArgs e)
        {
            Point p = e.GetPosition(_overlay);
            if (_drag != null)
            {
                ContinueDrag(p);
                return;
            }
            if (e.OriginalSource is DependencyObject source && IsInButton(source))
            {
                return; // over the "+" or the ×: keep them where they are
            }
            Part part = HitAt(p.X, out int index);
            _overlay.Cursor = part == Part.Start || part == Part.End ? Cursors.SizeWE : part == Part.Body ? Cursors.SizeAll : Cursors.Arrow;
            _hoverRange = index;
            _plusAt = part == Part.Gap && GapAround(TimeAt(p.X), out TimeRange gap) && gap.Length >= MinLength ? TimeAt(p.X) : -1;
            Redraw();
        }

        private void OnStripDown(object sender, MouseButtonEventArgs e)
        {
            if (_duration <= 0)
            {
                return;
            }
            Point p = e.GetPosition(_overlay);
            Part part = HitAt(p.X, out int index);
            if (part == Part.Gap)
            {
                if (_playing)
                {
                    Pause();
                }
                Seek(TimeAt(p.X));
                return;
            }
            if (_playing)
            {
                Pause();
            }
            _drag = new Drag { Part = part, Index = index, GrabTime = TimeAt(p.X), Original = _ranges[index], Down = p };
            _plusAt = -1;
            _overlay.CaptureMouse();
            e.Handled = true;
        }

        private void ContinueDrag(Point p)
        {
            Drag drag = _drag;
            if (!drag.Moved && Math.Abs(p.X - drag.Down.X) < 3)
            {
                return;
            }
            drag.Moved = true;
            double lower = drag.Index > 0 ? _ranges[drag.Index - 1].End : 0;
            double upper = drag.Index < _ranges.Count - 1 ? _ranges[drag.Index + 1].Start : _duration;
            double t = TimeAt(p.X);
            TimeRange r = drag.Original;
            switch (drag.Part)
            {
                case Part.Start:
                    double start = Math.Max(lower, Math.Min(t, r.End - MinLength));
                    _ranges[drag.Index] = new TimeRange(start, r.End);
                    Seek(start);
                    break;
                case Part.End:
                    double end = Math.Min(upper, Math.Max(t, r.Start + MinLength));
                    _ranges[drag.Index] = new TimeRange(r.Start, end);
                    Seek(end);
                    break;
                case Part.Body:
                    double shift = Math.Max(lower - r.Start, Math.Min(upper - r.End, t - drag.GrabTime));
                    _ranges[drag.Index] = new TimeRange(r.Start + shift, r.End + shift);
                    Seek(r.Start + shift);
                    break;
            }
            Redraw();
            UpdateSummary();
        }

        private void BeginDrag()
        {
            if (_playing)
            {
                Pause();
            }
            _plusAt = -1;
        }

        private void EndDrag() => Redraw();

        private void OnStripUp(object sender, MouseButtonEventArgs e)
        {
            Drag drag = _drag;
            if (drag == null)
            {
                return;
            }
            _drag = null;
            _overlay.ReleaseMouseCapture();
            if (!drag.Moved)
            {
                Seek(TimeAt(e.GetPosition(_overlay).X)); // a click on a stretch moves the playhead
            }
            Redraw();
        }

        /// <summary>The free stretch (not kept) around <paramref name="seconds"/>.</summary>
        private bool GapAround(double seconds, out TimeRange gap)
        {
            double lower = 0, upper = _duration;
            foreach (TimeRange r in _ranges)
            {
                if (r.Contains(seconds))
                {
                    gap = default;
                    return false;
                }
                if (r.End <= seconds)
                {
                    lower = Math.Max(lower, r.End);
                }
                else if (r.Start >= seconds)
                {
                    upper = Math.Min(upper, r.Start);
                }
            }
            gap = new TimeRange(lower, upper);
            return gap.Length > 0;
        }

        /// <summary>Adds a stretch centred on <paramref name="seconds"/>: a tenth of the video (at least 1 s), fitted in its gap.</summary>
        internal void AddRangeAt(double seconds)
        {
            if (seconds < 0 || !GapAround(seconds, out TimeRange gap) || gap.Length < MinLength)
            {
                return;
            }
            double length = Math.Min(gap.Length, Math.Max(1, _duration * 0.1));
            double start = Math.Max(gap.Start, Math.Min(seconds - length / 2, gap.End - length));
            _ranges.Add(new TimeRange(start, start + length));
            _ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
            _plusAt = -1;
            Seek(start);
            Redraw();
            UpdateSummary();
        }

        private void RemoveRange(int index)
        {
            if (_ranges.Count <= 1 || index < 0 || index >= _ranges.Count)
            {
                return;
            }
            _ranges.RemoveAt(index);
            _hoverRange = -1;
            Redraw();
            UpdateSummary();
        }

        // ═══ Drawing ═══

        private void Redraw()
        {
            _layer.Children.Clear();
            if (_duration <= 0)
            {
                _playhead.Visibility = Visibility.Collapsed;
                _plus.Visibility = Visibility.Collapsed;
                _remove.Visibility = Visibility.Collapsed;
                return;
            }
            Brush dim = Theme.Brush("Brush.Trim.Dim");
            Brush accent = Theme.Brush("Brush.Accent");
            Brush onAccent = Theme.Brush("Brush.OnAccent");
            double previous = 0;
            for (int i = 0; i <= _ranges.Count; i++)
            {
                double gapEnd = i < _ranges.Count ? XAt(_ranges[i].Start) : _stripWidth;
                if (gapEnd - previous > 0.5)
                {
                    var shade = new Rectangle { Width = gapEnd - previous, Height = _stripHeight, Fill = dim };
                    Canvas.SetLeft(shade, previous);
                    _layer.Children.Add(shade);
                }
                if (i < _ranges.Count)
                {
                    previous = XAt(_ranges[i].End);
                }
            }

            double radius = Theme.Get<CornerRadius>("Radius.Sm").TopLeft;
            _remove.Visibility = Visibility.Collapsed;
            for (int i = 0; i < _ranges.Count; i++)
            {
                double left = XAt(_ranges[i].Start), right = XAt(_ranges[i].End);
                double width = Math.Max(2 * _handle, right - left);
                left = Math.Min(left, _stripWidth - width);
                var frame = new Border
                {
                    Width = width,
                    Height = _stripHeight,
                    BorderBrush = accent,
                    BorderThickness = new Thickness(_handle, 3, _handle, 3),
                    CornerRadius = new CornerRadius(radius),
                };
                Canvas.SetLeft(frame, left);
                _layer.Children.Add(frame);
                foreach (double x in new[] { left + _handle / 2, left + width - _handle / 2 })
                {
                    var grip = new Rectangle { Width = 2, Height = _stripHeight * 0.36, RadiusX = 1, RadiusY = 1, Fill = onAccent };
                    Canvas.SetLeft(grip, x - 1);
                    Canvas.SetTop(grip, (_stripHeight - grip.Height) / 2);
                    _layer.Children.Add(grip);
                }
                if (i == _hoverRange && _ranges.Count > 1 && _drag == null)
                {
                    // Inside the stretch (top-right, clear of the handle), so reaching it never leaves the hover.
                    _removeIndex = i;
                    _remove.Visibility = Visibility.Visible;
                    double size = _remove.Width;
                    double inside = width - 2 * _handle;
                    double x = inside >= size + 6 ? left + width - _handle - size - 3 : left + width / 2 - size / 2;
                    Canvas.SetLeft(_remove, x);
                    Canvas.SetTop(_remove, 6);
                }

                // The stretch's length, under it.
                var length = new TextBlock
                {
                    Style = Theme.Get<Style>("Text.Caption"),
                    Foreground = i == _hoverRange || (_drag != null && _drag.Index == i) ? accent : Theme.Brush("Brush.Text.Secondary"),
                    Text = FormatLength(_ranges[i].Length),
                };
                length.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double labelWidth = length.DesiredSize.Width;
                Canvas.SetLeft(length, Math.Max(0, Math.Min(_stripWidth - labelWidth, left + width / 2 - labelWidth / 2)));
                Canvas.SetTop(length, _stripHeight + 3);
                _layer.Children.Add(length);
            }

            _playhead.Visibility = Visibility.Visible;
            Canvas.SetTop(_playhead, -4);
            if (_plusAt >= 0 && _drag == null)
            {
                _plus.Visibility = Visibility.Visible;
                Canvas.SetLeft(_plus, Math.Max(-_plusSize / 2, Math.Min(_stripWidth - _plusSize / 2, XAt(_plusAt) - _plusSize / 2)));
                Canvas.SetTop(_plus, (_stripHeight - _plusSize) / 2);
            }
            else
            {
                _plus.Visibility = Visibility.Collapsed;
            }
            PlaceHeadAndTime();
        }

        /// <summary>A stretch's length as people read it: "4,2 s" under a minute, "1:05" from there.</summary>
        internal static string FormatLength(double seconds) =>
            seconds < 59.95 ? seconds.ToString("0.0", System.Globalization.CultureInfo.GetCultureInfo("pt-BR")) + " s" : TimeRange.FormatTime(seconds);

        private void PlaceHeadAndTime()
        {
            Canvas.SetLeft(_playhead, Math.Max(0, Math.Min(_stripWidth - 2, XAt(_position) - 1)));
            UpdateTime();
        }


        private void UpdateTime() => _time.Text = TimeRange.FormatTime(_position) + " / " + TimeRange.FormatTime(_duration);

        private void UpdateSummary()
        {
            double kept = _ranges.Sum(r => r.Length);
            _trim.IsEnabled = _duration > 0 && kept >= MinLength;
            if (_duration <= 0)
            {
                _summary.Text = string.Empty;
                return;
            }
            string count = _ranges.Count == 1 ? "1 trecho" : _ranges.Count + " trechos";
            _summary.Text = $"{count} · {TimeRange.FormatTime(kept)} de {TimeRange.FormatTime(_duration)}";
        }

        // ═══ Window ═══

        private void Commit()
        {
            if (!_trim.IsEnabled)
            {
                return;
            }
            var ranges = _ranges.ToList();
            CloseEditor();
            Trimmed?.Invoke(ranges);
        }

        private void CloseEditor()
        {
            if (_closing)
            {
                return;
            }
            _closing = true;
            Cleanup();
            var card = (FrameworkElement)Content;
            var fade = new DoubleAnimation(0, Theme.Duration("Motion.Overlay.Out")) { EasingFunction = Theme.Ease("Ease.In") };
            fade.Completed += (s, e) => Close();
            card.BeginAnimation(OpacityProperty, fade);
            if (!Theme.Animate)
            {
                Close();
            }
        }

        private void Cleanup()
        {
            _closing = true;
            _clock.Stop();
            _seekTimer.Stop();
            _cancel.Cancel();
            _frameRequest?.Cancel();
            try
            {
                _media.Stop();
                _media.Close();
                _media.Source = null;
            }
            catch (InvalidOperationException)
            {
            }
            DeleteCopy(_copyPath);
            _copyPath = null;
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CloseEditor();
                e.Handled = true;
            }
            else if (e.Key == Key.Space)
            {
                TogglePlay();
                e.Handled = true;
            }
            else if (e.Key == Key.M)
            {
                ToggleMute();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && _trim.IsEnabled)
            {
                Commit();
                e.Handled = true;
            }
        }

        private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Drag the editor by its header and margins (not the preview, strip or buttons).
            if (!(e.OriginalSource is DependencyObject source) || IsInButton(source) || IsWithin(source, _overlay) || e.OriginalSource is MediaElement || e.OriginalSource is Image)
            {
                return;
            }
            if (e.GetPosition((IInputElement)Content).Y > 60)
            {
                return;
            }
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }

        private static bool IsInButton(DependencyObject node)
        {
            for (; node != null; node = node is Visual || node is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            {
                if (node is ButtonBase)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsWithin(DependencyObject node, DependencyObject ancestor)
        {
            for (; node != null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            {
                if (node == ancestor)
                {
                    return true;
                }
            }
            return false;
        }

        private void ApplyHostStyle(Button button, string key)
        {
            if (TryFindResource(key) is Style style)
            {
                button.Style = style;
            }
        }

        /// <summary>Dev/test hook: the editor's visual content (snapshots).</summary>
        internal FrameworkElement Stage => (FrameworkElement)Content;

        /// <summary>Dev/test hook: shows the "+" at <paramref name="seconds"/> as on hover (snapshots).</summary>
        internal void HoverForSnapshot(double seconds, int range)
        {
            _plusAt = seconds;
            _hoverRange = range;
            Redraw();
        }

        /// <summary>Dev/test hook: replaces the stretches (snapshots, tests).</summary>
        internal void SetRanges(IEnumerable<TimeRange> ranges)
        {
            _ranges.Clear();
            _ranges.AddRange(ranges.OrderBy(r => r.Start));
            Redraw();
            UpdateSummary();
        }

        /// <summary>Dev/test hook: puts a still in the preview and the strip (snapshots without a real video).</summary>
        internal void SetStills(BitmapSource still)
        {
            _status.Visibility = Visibility.Collapsed;
            _frame.Source = still;
            foreach (Image thumb in _thumbs)
            {
                thumb.Source = still;
                thumb.Opacity = 1;
            }
        }

        /// <summary>
        /// Dev/test hook: drags the first stretch's end (<paramref name="end"/> true) or start handle to
        /// <paramref name="seconds"/>, through the same code as the mouse; null releases it.
        /// </summary>
        internal void DragHandleForTest(bool? end, double seconds)
        {
            if (end == null)
            {
                if (_drag != null)
                {
                    _drag = null;
                    EndDrag();
                }
                return;
            }
            Part part = end.Value ? Part.End : Part.Start;
            if (_drag == null || _drag.Part != part)
            {
                double x = end.Value ? XAt(_ranges[0].End) : XAt(_ranges[0].Start);
                _drag = new Drag { Part = part, Index = 0, GrabTime = TimeAt(x), Original = _ranges[0], Down = new Point(x, 0), Moved = true };
                BeginDrag();
            }
            ContinueDrag(new Point(XAt(seconds), 0));
        }

        /// <summary>Dev/test hook: the screen point (physical pixels) on the strip's middle line at <paramref name="seconds"/>.</summary>
        internal Point StripPointForTest(double seconds) => _overlay.PointToScreen(new Point(XAt(seconds), _stripHeight / 2));

        /// <summary>Dev/test hook: the screen point at the centre of a button ("play", "remove", "mute").</summary>
        internal Point ButtonPointForTest(string name)
        {
            FrameworkElement button = name == "play" ? _play : name == "remove" ? (FrameworkElement)_remove : _mute;
            return button.IsVisible ? button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2)) : new Point(double.NaN, double.NaN);
        }

        /// <summary>Dev/test hook: shows the window without loading anything (snapshots).</summary>
        internal void ShowStatic()
        {
            Show();
            ((FrameworkElement)Content).Opacity = 1;
        }
    }
}
