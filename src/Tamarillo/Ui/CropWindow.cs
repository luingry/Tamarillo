using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Tamarillo.Engines;
using Tamarillo.Native;

namespace Tamarillo.Ui
{
    /// <summary>
    /// Quick crop editor for one image or video. The picture fills a stage with the kept area outlined in the
    /// accent (rule-of-thirds guides inside, everything else dimmed). Drag the area to move it, its corners and
    /// edges to resize it, or hold Alt and drag anywhere to draw a new one; the aspect chips lock a ratio. The
    /// mouse wheel zooms around the pointer and dragging outside the area pans the zoomed view. Videos play and
    /// pause in place (Media Foundation; frames from ffmpeg when Windows cannot play the format). "Crop" hands
    /// the area, as fractions of the upright picture, to the caller, which runs the job.
    /// </summary>
    internal sealed class CropWindow : Window
    {
        private readonly string _path;
        private readonly string _ffmpeg;
        private readonly bool _isVideo;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly double _stageWidth, _stageHeight, _handleSize, _maxZoom, _zoomStep;
        private readonly Canvas _stage;
        private readonly Grid _content;
        private readonly Image _still;
        private readonly MediaElement _media;
        private readonly Path _dim;
        private readonly Rectangle _frame;
        private readonly Line[] _guides = new Line[4];
        private readonly Rectangle[] _handles = new Rectangle[8];
        private readonly Border _sizePill;
        private readonly TextBlock _sizeText;
        private readonly Border _zoomPill;
        private readonly TextBlock _zoomText;
        private readonly TextBlock _status;
        private readonly List<Chip> _chips = new List<Chip>();
        private readonly Button _play;
        private readonly IconView _playIcon;
        private readonly Grid _scrub;
        private readonly Border _scrubFill;
        private readonly TextBlock _time;
        private readonly TextBlock _summary;
        private readonly Button _crop;
        private readonly DispatcherTimer _clock;
        private readonly ScaleTransform _scale = new ScaleTransform(1, 1);

        // Source = the upright picture in pixels; view = the stage, in DIPs.
        private double _sourceWidth, _sourceHeight;
        private Rect _area;
        private double _zoom = 1;
        private Point _offset;
        private double _ratio; // width / height; 0 = free
        private Drag _drag;
        private Point _lastMouse = new Point(-1, -1);

        private MediaInfo _info;
        private int _turn;
        private double _duration;
        private double _position;
        private bool _mediaOk;
        private bool _playing;
        private bool _scrubbing;
        private CancellationTokenSource _frameRequest;
        private bool _closing;

        public CropWindow(string path, string ffmpeg, bool isVideo)
        {
            _path = path;
            _ffmpeg = ffmpeg;
            _isVideo = isVideo;
            Resources.MergedDictionaries.Add(Theme.Resources);
            _stageWidth = Theme.Number("Crop.StageWidth");
            _stageHeight = Theme.Number("Crop.StageHeight");
            _handleSize = Theme.Number("Crop.Handle");
            _maxZoom = Theme.Number("Crop.MaxZoom");
            _zoomStep = Theme.Number("Crop.ZoomStep");
            const double padding = 14;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            ShowInTaskbar = false;
            Topmost = true;
            UseLayoutRounding = true;
            Title = "Crop";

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
            heading.Children.Add(new IconView { Icon = "Icon.Crop", Width = 16, Height = 16, Foreground = Theme.Brush("Brush.Accent"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            heading.Children.Add(new TextBlock { Style = Theme.Get<Style>("Text.BodyStrong"), Text = "Crop" });
            titles.Children.Add(heading);
            titles.Children.Add(new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Text = System.IO.Path.GetFileName(path), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
            header.Children.Add(titles);

            // ── Aspect chips ──
            var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            AddChip(chips, "Livre", 0);
            AddChip(chips, "Original", -1);
            AddChip(chips, "1:1", 1);
            AddChip(chips, "4:3", 4.0 / 3);
            AddChip(chips, "3:4", 3.0 / 4);
            AddChip(chips, "16:9", 16.0 / 9);
            AddChip(chips, "9:16", 9.0 / 16);
            UpdateChips();

            // ── Stage ──
            _still = new Image { Stretch = Stretch.Fill };
            _content = new Grid { IsHitTestVisible = false };
            _content.Children.Add(_still);
            if (isVideo)
            {
                _media = new MediaElement
                {
                    LoadedBehavior = MediaState.Manual,
                    UnloadedBehavior = MediaState.Close,
                    ScrubbingEnabled = true,
                    Stretch = Stretch.Fill,
                    Volume = 0.6,
                    Opacity = 0,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                _media.MediaOpened += OnMediaOpened;
                _media.MediaEnded += (s, e) =>
                {
                    _media.Position = TimeSpan.Zero; // loop: the crop is judged on the whole clip
                    _position = 0;
                    if (!_playing)
                    {
                        _media.Pause();
                    }
                };
                _media.MediaFailed += (s, e) =>
                {
                    Core.Diagnostics.Log?.Info("Crop preview: Windows cannot play this file, using ffmpeg frames (" + e.ErrorException?.Message + ")");
                    _mediaOk = false;
                    _media.Opacity = 0;
                    _still.Opacity = 1;
                    _play.Visibility = Visibility.Collapsed;
                };
                _content.Children.Add(_media);
            }

            _dim = new Path { Fill = Theme.Brush("Brush.Crop.Dim"), IsHitTestVisible = false };
            _frame = new Rectangle { Stroke = Theme.Brush("Brush.Accent"), StrokeThickness = Theme.Number("Crop.Border"), IsHitTestVisible = false };
            _stage = new Canvas
            {
                Width = _stageWidth,
                Height = _stageHeight,
                Background = Brushes.Transparent,
                ClipToBounds = true,
                Cursor = Cursors.Arrow,
            };
            _stage.Children.Add(_content);
            _stage.Children.Add(_dim);
            for (int i = 0; i < _guides.Length; i++)
            {
                _guides[i] = new Line { Stroke = Theme.Brush("Brush.Crop.Guide"), StrokeThickness = 1, IsHitTestVisible = false, SnapsToDevicePixels = true };
                _stage.Children.Add(_guides[i]);
            }
            _stage.Children.Add(_frame);
            for (int i = 0; i < _handles.Length; i++)
            {
                _handles[i] = new Rectangle
                {
                    Width = _handleSize,
                    Height = _handleSize,
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = Theme.Brush("Brush.Accent"),
                    Stroke = Theme.Brush("Brush.OnAccent"),
                    StrokeThickness = 1,
                    IsHitTestVisible = false,
                };
                _stage.Children.Add(_handles[i]);
            }
            _sizeText = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Foreground = Theme.Brush("Brush.Text.Primary") };
            _sizePill = new Border
            {
                Background = Theme.Brush("Brush.Surface3"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"),
                Padding = new Thickness(8, 2, 8, 2),
                Child = _sizeText,
                IsHitTestVisible = false,
            };
            _stage.Children.Add(_sizePill);
            _stage.MouseLeftButtonDown += OnStageDown;
            _stage.MouseDown += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    BeginPan(e.GetPosition(_stage));
                    e.Handled = true;
                }
            };
            _stage.MouseMove += OnStageMove;
            _stage.MouseUp += OnStageUp;
            _stage.MouseWheel += OnStageWheel;
            _stage.MouseLeave += (s, e) => _lastMouse = new Point(-1, -1);
            _stage.LostMouseCapture += (s, e) => _drag = null;

            _status = new TextBlock
            {
                Style = Theme.Get<Style>("Text.Caption"),
                Text = "Carregando…",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            _zoomText = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Foreground = Theme.Brush("Brush.Text.Primary") };
            _zoomPill = new Border
            {
                Background = Theme.Brush("Brush.Surface3"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(10),
                Child = _zoomText,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                ToolTip = "Zoom",
            };
            var stageGrid = new Grid();
            stageGrid.Children.Add(_status);
            stageGrid.Children.Add(_stage);
            stageGrid.Children.Add(_zoomPill);
            var stageFrame = new Border
            {
                Width = _stageWidth,
                Height = _stageHeight,
                Background = Theme.Brush("Brush.Canvas"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Md"),
                ClipToBounds = true,
                Child = stageGrid,
            };

            var hint = new TextBlock
            {
                Style = Theme.Get<Style>("Text.Caption"),
                Foreground = Theme.Brush("Brush.Text.Tertiary"),
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                Text = "Alt + arrastar: nova área · Roda do mouse: zoom · Arrastar fora da área: mover a vista · 0: ajustar",
            };

            // ── Video transport ──
            FrameworkElement transport = null;
            _playIcon = new IconView { Icon = "Icon.Play", Width = 14, Height = 14, Foreground = Theme.Brush("Brush.Text.Primary") };
            _play = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = 32,
                Height = 32,
                Background = Theme.Brush("Brush.Surface3"),
                ToolTip = "Reproduzir (Espaço)",
                Visibility = Visibility.Collapsed,
                Content = _playIcon,
                Margin = new Thickness(0, 0, 10, 0),
            };
            _play.Click += (s, e) => TogglePlay();
            _time = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            double scrubHeight = Theme.Number("Crop.ScrubHeight");
            _scrubFill = new Border
            {
                Height = scrubHeight,
                Width = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Brush.Accent"),
                CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"),
                IsHitTestVisible = false,
            };
            _scrub = new Grid { Height = 24, Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "Posição do vídeo" };
            _scrub.Children.Add(new Border { Height = scrubHeight, VerticalAlignment = VerticalAlignment.Center, Background = Theme.Brush("Brush.Surface3"), CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"), IsHitTestVisible = false });
            _scrub.Children.Add(_scrubFill);
            _scrub.MouseLeftButtonDown += (s, e) =>
            {
                _scrubbing = true;
                _scrub.CaptureMouse();
                ScrubTo(e.GetPosition(_scrub).X);
                e.Handled = true;
            };
            _scrub.MouseMove += (s, e) =>
            {
                if (_scrubbing)
                {
                    ScrubTo(e.GetPosition(_scrub).X);
                }
            };
            _scrub.MouseLeftButtonUp += (s, e) =>
            {
                _scrubbing = false;
                _scrub.ReleaseMouseCapture();
            };
            _scrub.LostMouseCapture += (s, e) => _scrubbing = false;
            _scrub.SizeChanged += (s, e) => UpdateTransport();
            if (isVideo)
            {
                var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
                DockPanel.SetDock(_play, Dock.Left);
                DockPanel.SetDock(_time, Dock.Right);
                row.Children.Add(_play);
                row.Children.Add(_time);
                row.Children.Add(_scrub);
                transport = row;
            }

            // ── Footer ──
            _summary = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), VerticalAlignment = VerticalAlignment.Center };
            var cancel = new Button { Content = "Cancelar", Margin = new Thickness(0, 0, 8, 0), MinWidth = 88 };
            ApplyHostStyle(cancel, "Button.Secondary");
            cancel.Click += (s, e) => CloseEditor();
            _crop = new Button { Content = "Crop", MinWidth = 88, IsEnabled = false, ToolTip = isVideo ? "Corta o vídeo na área marcada (MP4)" : "Corta a imagem na área marcada" };
            ApplyHostStyle(_crop, "Button.Primary");
            _crop.Click += (s, e) => Commit();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(cancel);
            buttons.Children.Add(_crop);
            var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
            DockPanel.SetDock(buttons, Dock.Right);
            footer.Children.Add(buttons);
            footer.Children.Add(_summary);

            var body = new StackPanel { Width = _stageWidth };
            body.Children.Add(header);
            body.Children.Add(chips);
            body.Children.Add(stageFrame);
            if (transport != null)
            {
                body.Children.Add(transport);
            }
            body.Children.Add(hint);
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

            _clock = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
            _clock.Tick += (s, e) => OnClock();
            PreviewKeyDown += OnKey;
            PreviewKeyUp += (s, e) =>
            {
                if (IsAlt(e))
                {
                    RefreshCursor();
                    e.Handled = true;
                }
            };
            Closed += (s, e) => Cleanup();
            Redraw();
        }

        /// <summary>The user chose the area: run the crop.</summary>
        public event Action<CropRect> Cropped;

        /// <summary>The kept area as fractions of the upright picture.</summary>
        internal CropRect Area => _sourceWidth <= 0 ? CropRect.Full
            : new CropRect(_area.X / _sourceWidth, _area.Y / _sourceHeight, _area.Width / _sourceWidth, _area.Height / _sourceHeight);

        internal double Zoom => _zoom;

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
            Dispatcher.BeginInvoke(new Action(() => _ = LoadAsync()), DispatcherPriority.Background);
        }

        // ═══ Loading ═══

        private async Task LoadAsync()
        {
            try
            {
                if (_isVideo)
                {
                    await LoadVideoAsync(_cancel.Token).ConfigureAwait(true);
                }
                else
                {
                    await LoadImageAsync(_cancel.Token).ConfigureAwait(true);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Crop load failed: " + ex.Message);
                if (!_closing)
                {
                    _status.Text = _isVideo ? "Não foi possível ler este vídeo." : "Não foi possível abrir esta imagem.";
                }
            }
        }

        private async Task LoadImageAsync(CancellationToken token)
        {
            BitmapSource preview = null;
            Size size = Size.Empty;
            try
            {
                Tuple<Size, BitmapSource> loaded = await StaWorker.Run(() => Tuple.Create(UprightSize(_path), ImageEngine.Load(_path, maxEdge: 2400).Bitmap)).ConfigureAwait(true);
                size = loaded.Item1;
                preview = loaded.Item2;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) && _ffmpeg != null)
            {
                // Formats Windows cannot read (AVIF without the extension, odd WebP): ffmpeg reads them.
                MediaInfo info = await FfmpegEngine.ProbeAsync(_ffmpeg, _path, token).ConfigureAwait(true);
                if (info.Width > 0 && info.Height > 0)
                {
                    size = new Size(info.Width, info.Height);
                    preview = Decode(await FfmpegEngine.FrameAsync(_ffmpeg, _path, 0, Math.Min(info.Height, 2400), token).ConfigureAwait(true));
                }
            }
            if (_closing)
            {
                return;
            }
            if (preview == null || size.IsEmpty || size.Width < 1 || size.Height < 1)
            {
                _status.Text = "Não foi possível abrir esta imagem.";
                return;
            }
            SetSource(preview, size.Width, size.Height);
        }

        private async Task LoadVideoAsync(CancellationToken token)
        {
            MediaInfo info = await FfmpegEngine.ProbeAsync(_ffmpeg, _path, token).ConfigureAwait(true);
            if (_closing)
            {
                return;
            }
            if (!info.HasVideo || info.Width < 2 || info.Height < 2)
            {
                _status.Text = "Não foi possível ler este vídeo.";
                return;
            }
            _info = info;
            _duration = info.Duration;
            // A moment a little in: first frames are often black.
            _position = _duration > 0 ? Math.Min(1, _duration * 0.1) : 0;
            byte[] jpeg = await FfmpegEngine.FrameAsync(_ffmpeg, _path, _position, Math.Min(info.Height, 1080), token).ConfigureAwait(true);
            if (_closing)
            {
                return;
            }
            BitmapSource still = Decode(jpeg);
            SetSource(still, info.Width, info.Height);
            if (still == null)
            {
                _status.Visibility = Visibility.Visible;
                _status.Text = "Carregando…";
            }
            if (_duration > 0)
            {
                _media.Source = new Uri(_path);
                _media.Play();
                _media.Pause();
            }
            UpdateTransport();
        }

        /// <summary>The picture's size once upright (EXIF orientations 5–8 swap the sides).</summary>
        private static Size UprightSize(string path)
        {
            using (var stream = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            {
                BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                BitmapFrame frame = decoder.Frames[0];
                int orientation = ImageEngine.ReadOrientation(frame);
                return orientation >= 5 ? new Size(frame.PixelHeight, frame.PixelWidth) : new Size(frame.PixelWidth, frame.PixelHeight);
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
            image.StreamSource = new System.IO.MemoryStream(jpeg);
            image.EndInit();
            image.Freeze();
            return image;
        }

        /// <summary>Shows <paramref name="preview"/> as a picture of <paramref name="width"/>×<paramref name="height"/> source pixels, whole area kept.</summary>
        internal void SetSource(BitmapSource preview, double width, double height)
        {
            _sourceWidth = width;
            _sourceHeight = height;
            _still.Source = preview;
            if (preview != null)
            {
                _status.Visibility = Visibility.Collapsed;
            }
            _area = new Rect(0, 0, width, height);
            if (_ratio != 0)
            {
                ApplyRatio(_ratio);
            }
            ResetView();
        }

        private void OnMediaOpened(object sender, RoutedEventArgs e)
        {
            if (_closing)
            {
                return;
            }
            _mediaOk = true;
            _frameRequest?.Cancel();
            _turn = TrimWindow.PreviewRotation(_info, _media.NaturalVideoWidth, _media.NaturalVideoHeight);
            _media.LayoutTransform = _turn == 0 ? Transform.Identity : new RotateTransform(_turn);
            _media.Position = TimeSpan.FromSeconds(_position);
            _media.Opacity = 1;
            _still.Opacity = 0;
            _status.Visibility = Visibility.Collapsed;
            _play.Visibility = Visibility.Visible;
            Layout();
        }

        // ═══ View ═══

        /// <summary>Room around the picture so handles on its edges are never clipped by the stage.</summary>
        private double Inset => _handleSize;

        private double Fit => _sourceWidth <= 0 ? 1 : Math.Min((_stageWidth - 2 * Inset) / _sourceWidth, (_stageHeight - 2 * Inset) / _sourceHeight);

        /// <summary>View DIPs per source pixel.</summary>
        private double Scale => Fit * _zoom;

        private Point ToView(Point source) => new Point(_offset.X + source.X * Scale, _offset.Y + source.Y * Scale);

        private Point ToSource(Point view) => new Point((view.X - _offset.X) / Scale, (view.Y - _offset.Y) / Scale);

        private Point ClampToPicture(Point p) => new Point(Math.Max(0, Math.Min(_sourceWidth, p.X)), Math.Max(0, Math.Min(_sourceHeight, p.Y)));

        /// <summary>Smallest side the area may have, in source pixels: comfortable on screen, never beyond the picture.</summary>
        private double MinSide => Math.Min(Math.Min(_sourceWidth, _sourceHeight), Math.Max(16, 3 * _handleSize / Scale));

        internal void ResetView()
        {
            _zoom = 1;
            ClampOffset(center: true);
            Layout();
        }

        /// <summary>Zooms by <paramref name="factor"/> keeping the picture point under <paramref name="view"/> where it is.</summary>
        internal void ZoomAt(Point view, double factor)
        {
            if (_sourceWidth <= 0)
            {
                return;
            }
            Point anchor = ToSource(view);
            double zoom = Math.Max(1, Math.Min(_maxZoom, _zoom * factor));
            if (Math.Abs(zoom - _zoom) < 1e-6)
            {
                return;
            }
            _zoom = zoom;
            _offset = new Point(view.X - anchor.X * Scale, view.Y - anchor.Y * Scale);
            ClampOffset(center: false);
            Layout();
        }

        /// <summary>A picture smaller than the stage stays centred; a larger one may not leave a gap at an edge.</summary>
        private void ClampOffset(bool center)
        {
            double width = _sourceWidth * Scale, height = _sourceHeight * Scale;
            double pad = Inset;
            double x = center || width <= _stageWidth - 2 * pad ? (_stageWidth - width) / 2 : Math.Max(_stageWidth - pad - width, Math.Min(pad, _offset.X));
            double y = center || height <= _stageHeight - 2 * pad ? (_stageHeight - height) / 2 : Math.Max(_stageHeight - pad - height, Math.Min(pad, _offset.Y));
            _offset = new Point(x, y);
        }

        private void Layout()
        {
            double width = _sourceWidth * Scale, height = _sourceHeight * Scale;
            _content.Width = width;
            _content.Height = height;
            Canvas.SetLeft(_content, _offset.X);
            Canvas.SetTop(_content, _offset.Y);
            if (_media != null)
            {
                bool quarter = _turn == 90 || _turn == 270;
                _media.Width = quarter ? height : width;
                _media.Height = quarter ? width : height;
            }
            // Downscaled previews look soft when blown up; keep the scaler sharp-ish while zoomed in.
            RenderOptions.SetBitmapScalingMode(_still, _zoom > 2 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
            _zoomPill.Visibility = _sourceWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
            _zoomText.Text = Math.Round(Scale * 100) + "%";
            Redraw();
        }

        private void Redraw()
        {
            bool ready = _sourceWidth > 0 && _area.Width > 0 && _area.Height > 0;
            Visibility visible = ready ? Visibility.Visible : Visibility.Collapsed;
            _dim.Visibility = visible;
            _frame.Visibility = visible;
            _sizePill.Visibility = visible;
            foreach (Line guide in _guides)
            {
                guide.Visibility = visible;
            }
            foreach (Rectangle handle in _handles)
            {
                handle.Visibility = visible;
            }
            UpdateSummary();
            if (!ready)
            {
                return;
            }
            Rect v = new Rect(ToView(_area.TopLeft), ToView(_area.BottomRight));
            var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
            dim.Children.Add(new RectangleGeometry(new Rect(0, 0, _stageWidth, _stageHeight)));
            dim.Children.Add(new RectangleGeometry(v));
            dim.Freeze();
            _dim.Data = dim;

            Canvas.SetLeft(_frame, v.X);
            Canvas.SetTop(_frame, v.Y);
            _frame.Width = v.Width;
            _frame.Height = v.Height;

            for (int i = 0; i < 2; i++)
            {
                double x = Math.Round(v.X + v.Width * (i + 1) / 3) + 0.5;
                SetLine(_guides[i], x, v.Top, x, v.Bottom);
                double y = Math.Round(v.Y + v.Height * (i + 1) / 3) + 0.5;
                SetLine(_guides[i + 2], v.Left, y, v.Right, y);
            }

            int index = 0;
            foreach ((int dx, int dy) in HandleDirections)
            {
                Rectangle handle = _handles[index++];
                Point at = HandlePoint(v, dx, dy);
                Canvas.SetLeft(handle, at.X - _handleSize / 2);
                Canvas.SetTop(handle, at.Y - _handleSize / 2);
                // Edge handles only where the side is long enough to tell them from the corners.
                bool edge = dx == 0 || dy == 0;
                bool roomy = dx == 0 ? v.Width > 4 * _handleSize : v.Height > 4 * _handleSize;
                handle.Visibility = !edge || roomy ? Visibility.Visible : Visibility.Collapsed;
            }

            PixelRect pixels = Area.ToPixels((int)Math.Round(_sourceWidth), (int)Math.Round(_sourceHeight), _isVideo);
            _sizeText.Text = pixels.Width + " × " + pixels.Height;
            _sizePill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double pillWidth = _sizePill.DesiredSize.Width, pillHeight = _sizePill.DesiredSize.Height;
            // Above the area's top-left corner; inside it when there is no room above.
            bool above = v.Y - pillHeight - 6 >= 4;
            double pillX = above ? v.X : v.X + 6;
            double pillY = above ? v.Y - pillHeight - 6 : Math.Max(4, v.Y) + 6;
            Canvas.SetLeft(_sizePill, Math.Max(4, Math.Min(_stageWidth - pillWidth - 4, pillX)));
            Canvas.SetTop(_sizePill, Math.Max(4, Math.Min(_stageHeight - pillHeight - 4, pillY)));
        }

        private static void SetLine(Line line, double x1, double y1, double x2, double y2)
        {
            line.X1 = x1;
            line.Y1 = y1;
            line.X2 = x2;
            line.Y2 = y2;
        }

        private static readonly (int, int)[] HandleDirections = { (-1, -1), (0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0) };

        private static Point HandlePoint(Rect v, int dx, int dy) =>
            new Point(dx < 0 ? v.Left : dx > 0 ? v.Right : v.Left + v.Width / 2, dy < 0 ? v.Top : dy > 0 ? v.Bottom : v.Top + v.Height / 2);

        private void UpdateSummary()
        {
            bool ready = _sourceWidth > 0 && _area.Width > 0;
            _crop.IsEnabled = ready && !Area.IsFull;
            if (!ready)
            {
                _summary.Text = string.Empty;
                return;
            }
            PixelRect pixels = Area.ToPixels((int)Math.Round(_sourceWidth), (int)Math.Round(_sourceHeight), _isVideo);
            _summary.Text = $"{pixels.Width} × {pixels.Height} px de {Math.Round(_sourceWidth)} × {Math.Round(_sourceHeight)}";
        }

        // ═══ Aspect ═══

        private sealed class Chip
        {
            public Border Border;
            public TextBlock Text;
            public double Ratio;
        }

        private void AddChip(Panel panel, string label, double ratio)
        {
            var text = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), Text = label };
            var border = new Border
            {
                CornerRadius = Theme.Get<CornerRadius>("Radius.Pill"),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                Child = text,
                ToolTip = ratio == 0 ? "Proporção livre" : ratio < 0 ? "Proporção do original" : "Proporção " + label,
            };
            var chip = new Chip { Border = border, Text = text, Ratio = ratio };
            border.MouseLeftButtonUp += (s, e) => SetRatio(chip.Ratio);
            _chips.Add(chip);
            panel.Children.Add(border);
        }

        private void UpdateChips()
        {
            foreach (Chip chip in _chips)
            {
                bool selected = chip.Ratio == _selectedChip;
                chip.Border.Background = Theme.Brush(selected ? "Brush.Accent" : "Brush.Surface3");
                chip.Text.Foreground = Theme.Brush(selected ? "Brush.OnAccent" : "Brush.Text.Secondary");
            }
        }

        private double _selectedChip;

        /// <summary>Locks the area to a ratio (0 = free, negative = the original's) as the largest such area, kept where it was.</summary>
        internal void SetRatio(double chipRatio)
        {
            _selectedChip = chipRatio;
            UpdateChips();
            double ratio = chipRatio < 0 ? (_sourceHeight > 0 ? _sourceWidth / _sourceHeight : 0) : chipRatio;
            _ratio = ratio;
            if (_sourceWidth > 0 && ratio > 0)
            {
                ApplyRatio(ratio);
                Redraw();
            }
        }

        private void ApplyRatio(double ratio)
        {
            double width = _sourceWidth, height = width / ratio;
            if (height > _sourceHeight)
            {
                height = _sourceHeight;
                width = height * ratio;
            }
            Point center = new Point(_area.X + _area.Width / 2, _area.Y + _area.Height / 2);
            double x = Math.Max(0, Math.Min(_sourceWidth - width, center.X - width / 2));
            double y = Math.Max(0, Math.Min(_sourceHeight - height, center.Y - height / 2));
            _area = new Rect(x, y, width, height);
        }

        // ═══ Stage interaction ═══

        private enum DragKind
        {
            Move,
            Resize,
            Create,
            Pan,
        }

        private sealed class Drag
        {
            public DragKind Kind;
            public int Dx, Dy;
            public Point Down;
            public Rect Original;
            public Point OriginalOffset;
            public Point Anchor;
            public bool Moved;
        }

        /// <summary>What is under a view point: a handle (direction), the area's body (0,0 + inside), or outside.</summary>
        private bool HitAt(Point p, out int dx, out int dy)
        {
            dx = dy = 0;
            if (_sourceWidth <= 0)
            {
                return false;
            }
            Rect v = new Rect(ToView(_area.TopLeft), ToView(_area.BottomRight));
            double reach = _handleSize;
            foreach ((int hx, int hy) in HandleDirections)
            {
                if (hx != 0 && hy != 0 && (HandlePoint(v, hx, hy) - p).Length <= reach)
                {
                    dx = hx;
                    dy = hy;
                    return true;
                }
            }
            bool withinY = p.Y >= v.Top - reach && p.Y <= v.Bottom + reach;
            bool withinX = p.X >= v.Left - reach && p.X <= v.Right + reach;
            if (withinY && Math.Abs(p.X - v.Left) <= reach * 0.8)
            {
                dx = -1;
                return true;
            }
            if (withinY && Math.Abs(p.X - v.Right) <= reach * 0.8)
            {
                dx = 1;
                return true;
            }
            if (withinX && Math.Abs(p.Y - v.Top) <= reach * 0.8)
            {
                dy = -1;
                return true;
            }
            if (withinX && Math.Abs(p.Y - v.Bottom) <= reach * 0.8)
            {
                dy = 1;
                return true;
            }
            return v.Contains(p);
        }

        private static bool AltDown => (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        private void OnStageDown(object sender, MouseButtonEventArgs e)
        {
            if (_sourceWidth <= 0)
            {
                return;
            }
            Point p = e.GetPosition(_stage);
            if (AltDown)
            {
                Point anchor = ClampToPicture(ToSource(p));
                _drag = new Drag { Kind = DragKind.Create, Down = p, Anchor = anchor, Original = _area };
            }
            else if (HitAt(p, out int dx, out int dy))
            {
                _drag = new Drag { Kind = dx == 0 && dy == 0 ? DragKind.Move : DragKind.Resize, Dx = dx, Dy = dy, Down = p, Original = _area };
            }
            else
            {
                BeginPan(p);
                e.Handled = true;
                return;
            }
            _stage.CaptureMouse();
            e.Handled = true;
        }

        private void BeginPan(Point p)
        {
            if (_sourceWidth <= 0)
            {
                return;
            }
            _drag = new Drag { Kind = DragKind.Pan, Down = p, OriginalOffset = _offset };
            _stage.Cursor = _zoom > 1 ? Cursors.SizeAll : Cursors.Arrow;
            _stage.CaptureMouse();
        }

        private void OnStageMove(object sender, MouseEventArgs e)
        {
            Point p = e.GetPosition(_stage);
            _lastMouse = p;
            if (_drag == null)
            {
                RefreshCursor();
                return;
            }
            Drag drag = _drag;
            if (!drag.Moved && (p - drag.Down).Length < 3)
            {
                return;
            }
            drag.Moved = true;
            switch (drag.Kind)
            {
                case DragKind.Pan:
                    _offset = new Point(drag.OriginalOffset.X + p.X - drag.Down.X, drag.OriginalOffset.Y + p.Y - drag.Down.Y);
                    ClampOffset(center: false);
                    Layout();
                    return;
                case DragKind.Move:
                    double shiftX = (p.X - drag.Down.X) / Scale, shiftY = (p.Y - drag.Down.Y) / Scale;
                    double x = Math.Max(0, Math.Min(_sourceWidth - drag.Original.Width, drag.Original.X + shiftX));
                    double y = Math.Max(0, Math.Min(_sourceHeight - drag.Original.Height, drag.Original.Y + shiftY));
                    _area = new Rect(x, y, drag.Original.Width, drag.Original.Height);
                    break;
                case DragKind.Resize:
                    _area = Resize(drag.Original, drag.Dx, drag.Dy, ClampToPicture(ToSource(p)));
                    break;
                case DragKind.Create:
                    _area = Create(drag.Anchor, ClampToPicture(ToSource(p)));
                    break;
            }
            Redraw();
        }

        private void OnStageUp(object sender, MouseButtonEventArgs e)
        {
            if (_drag == null)
            {
                return;
            }
            _drag = null;
            _stage.ReleaseMouseCapture();
            RefreshCursor();
            Redraw();
        }

        private void OnStageWheel(object sender, MouseWheelEventArgs e)
        {
            ZoomAt(e.GetPosition(_stage), WheelFactor(e.Delta, _zoomStep));
            e.Handled = true;
        }

        /// <summary>
        /// Zoom factor for a wheel delta, proportional to it: one notch (120) is one step whether it arrives
        /// whole or, from smooth-scrolling tools and precision touchpads, as many small fractions.
        /// </summary>
        internal static double WheelFactor(int delta, double step) => Math.Pow(step, delta / 120.0);

        private void RefreshCursor()
        {
            if (_drag != null)
            {
                return;
            }
            Point p = _lastMouse;
            if (p.X < 0 || _sourceWidth <= 0)
            {
                _stage.Cursor = Cursors.Arrow;
                return;
            }
            if (AltDown)
            {
                _stage.Cursor = Cursors.Cross;
                return;
            }
            if (!HitAt(p, out int dx, out int dy))
            {
                _stage.Cursor = _zoom > 1 ? Cursors.Hand : Cursors.Arrow;
                return;
            }
            _stage.Cursor = dx == 0 && dy == 0 ? Cursors.SizeAll
                : dx == 0 ? Cursors.SizeNS
                : dy == 0 ? Cursors.SizeWE
                : dx == dy ? Cursors.SizeNWSE : Cursors.SizeNESW;
        }

        /// <summary>The area after dragging the handle (<paramref name="dx"/>, <paramref name="dy"/>) to <paramref name="to"/> (source pixels).</summary>
        internal Rect Resize(Rect original, int dx, int dy, Point to)
        {
            double min = MinSide;
            if (_ratio <= 0)
            {
                double left = original.Left, right = original.Right, top = original.Top, bottom = original.Bottom;
                if (dx < 0)
                {
                    left = Math.Max(0, Math.Min(to.X, right - min));
                }
                else if (dx > 0)
                {
                    right = Math.Min(_sourceWidth, Math.Max(to.X, left + min));
                }
                if (dy < 0)
                {
                    top = Math.Max(0, Math.Min(to.Y, bottom - min));
                }
                else if (dy > 0)
                {
                    bottom = Math.Min(_sourceHeight, Math.Max(to.Y, top + min));
                }
                return new Rect(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
            }
            if (dx != 0 && dy != 0)
            {
                var anchor = new Point(dx > 0 ? original.Left : original.Right, dy > 0 ? original.Top : original.Bottom);
                return FromCorner(anchor, dx, dy, to, min);
            }
            double r = _ratio;
            if (dx != 0)
            {
                double ax = dx > 0 ? original.Left : original.Right;
                double cy = original.Y + original.Height / 2;
                double availableWidth = dx > 0 ? _sourceWidth - ax : ax;
                double availableHeight = 2 * Math.Min(cy, _sourceHeight - cy);
                double width = Math.Min(availableWidth, Math.Max(min, Math.Abs(to.X - ax)));
                double height = width / r;
                if (height > availableHeight)
                {
                    height = availableHeight;
                    width = height * r;
                }
                return new Rect(dx > 0 ? ax : ax - width, cy - height / 2, width, height);
            }
            else
            {
                double ay = dy > 0 ? original.Top : original.Bottom;
                double cx = original.X + original.Width / 2;
                double availableHeight = dy > 0 ? _sourceHeight - ay : ay;
                double availableWidth = 2 * Math.Min(cx, _sourceWidth - cx);
                double height = Math.Min(availableHeight, Math.Max(min, Math.Abs(to.Y - ay)));
                double width = height * r;
                if (width > availableWidth)
                {
                    width = availableWidth;
                    height = width / r;
                }
                return new Rect(cx - width / 2, dy > 0 ? ay : ay - height, width, height);
            }
        }

        /// <summary>A new area from <paramref name="anchor"/> to <paramref name="to"/> (Alt + drag), in the locked ratio if any.</summary>
        internal Rect Create(Point anchor, Point to)
        {
            int dx = to.X >= anchor.X ? 1 : -1, dy = to.Y >= anchor.Y ? 1 : -1;
            if (_ratio > 0)
            {
                return FromCorner(anchor, dx, dy, to, 1);
            }
            double width = Math.Max(1, Math.Abs(to.X - anchor.X)), height = Math.Max(1, Math.Abs(to.Y - anchor.Y));
            double x = Math.Max(0, Math.Min(_sourceWidth - width, Math.Min(anchor.X, to.X)));
            double y = Math.Max(0, Math.Min(_sourceHeight - height, Math.Min(anchor.Y, to.Y)));
            return new Rect(x, y, width, height);
        }

        /// <summary>The largest area of the locked ratio from a fixed corner towards <paramref name="to"/>, inside the picture.</summary>
        private Rect FromCorner(Point anchor, int dx, int dy, Point to, double min)
        {
            double r = _ratio;
            double availableWidth = dx > 0 ? _sourceWidth - anchor.X : anchor.X;
            double availableHeight = dy > 0 ? _sourceHeight - anchor.Y : anchor.Y;
            double width = Math.Max(min, Math.Abs(to.X - anchor.X));
            double height = Math.Max(min, Math.Abs(to.Y - anchor.Y));
            if (width / height > r)
            {
                width = height * r;
            }
            else
            {
                height = width / r;
            }
            if (width > availableWidth)
            {
                width = availableWidth;
                height = width / r;
            }
            if (height > availableHeight)
            {
                height = availableHeight;
                width = height * r;
            }
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            return new Rect(dx > 0 ? anchor.X : anchor.X - width, dy > 0 ? anchor.Y : anchor.Y - height, width, height);
        }

        // ═══ Playback ═══

        private void TogglePlay()
        {
            if (!_mediaOk)
            {
                return;
            }
            if (_playing)
            {
                Pause();
                return;
            }
            _playing = true;
            _playIcon.Icon = "Icon.Pause";
            _play.ToolTip = "Pausar (Espaço)";
            _media.Play();
            _clock.Start();
        }

        private void Pause()
        {
            _playing = false;
            _clock.Stop();
            _media?.Pause();
            _playIcon.Icon = "Icon.Play";
            _play.ToolTip = "Reproduzir (Espaço)";
        }

        private void OnClock()
        {
            if (_mediaOk && !_scrubbing)
            {
                _position = _media.Position.TotalSeconds;
                UpdateTransport();
            }
        }

        private void ScrubTo(double x)
        {
            if (_duration <= 0 || _scrub.ActualWidth <= 0)
            {
                return;
            }
            _position = Math.Max(0, Math.Min(_duration, x / _scrub.ActualWidth * _duration));
            if (_mediaOk)
            {
                _media.Position = TimeSpan.FromSeconds(_position);
            }
            else
            {
                RequestFrame(_position);
            }
            UpdateTransport();
        }

        private void UpdateTransport()
        {
            if (!_isVideo)
            {
                return;
            }
            double fraction = _duration > 0 ? Math.Max(0, Math.Min(1, _position / _duration)) : 0;
            _scrubFill.Width = _scrub.ActualWidth * fraction;
            _time.Text = _duration > 0 ? TimeRange.FormatTime(_position) + " / " + TimeRange.FormatTime(_duration) : string.Empty;
        }

        /// <summary>Preview without Media Foundation: the frame at the position from ffmpeg, latest request wins.</summary>
        private void RequestFrame(double seconds)
        {
            if (_mediaOk || _duration <= 0 || _closing || _ffmpeg == null)
            {
                return;
            }
            _frameRequest?.Cancel();
            var request = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            _frameRequest = request;
            _ = LoadFrameAsync(seconds, request);
        }

        private async Task LoadFrameAsync(double seconds, CancellationTokenSource request)
        {
            try
            {
                await Task.Delay(60, request.Token).ConfigureAwait(true);
                int height = (int)Math.Min(_sourceHeight, 1080);
                byte[] jpeg = await FfmpegEngine.FrameAsync(_ffmpeg, _path, Math.Min(seconds, Math.Max(0, _duration - 0.05)), height, request.Token).ConfigureAwait(true);
                if (request == _frameRequest && !_closing)
                {
                    BitmapSource bitmap = Decode(jpeg);
                    if (bitmap != null)
                    {
                        _still.Source = bitmap;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Crop preview frame failed: " + ex.Message);
            }
        }

        // ═══ Window ═══

        private void Commit()
        {
            if (!_crop.IsEnabled)
            {
                return;
            }
            CropRect area = Area;
            CloseEditor();
            Cropped?.Invoke(area);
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
            _cancel.Cancel();
            _frameRequest?.Cancel();
            if (_media == null)
            {
                return;
            }
            try
            {
                _media.Stop();
                _media.Close();
                _media.Source = null;
            }
            catch (InvalidOperationException)
            {
            }
        }

        private static bool IsAlt(KeyEventArgs e) => e.Key == Key.System && (e.SystemKey == Key.LeftAlt || e.SystemKey == Key.RightAlt);

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (IsAlt(e))
            {
                // Alt alone would enter menu mode; here it only switches the pointer to "draw a new area".
                RefreshCursor();
                e.Handled = true;
                return;
            }
            switch (e.Key)
            {
                case Key.Escape:
                    CloseEditor();
                    break;
                case Key.Enter:
                    Commit();
                    break;
                case Key.Space:
                    TogglePlay();
                    break;
                case Key.D0:
                case Key.NumPad0:
                    ResetView();
                    break;
                case Key.OemPlus:
                case Key.Add:
                    ZoomAt(new Point(_stageWidth / 2, _stageHeight / 2), _zoomStep);
                    break;
                case Key.OemMinus:
                case Key.Subtract:
                    ZoomAt(new Point(_stageWidth / 2, _stageHeight / 2), 1 / _zoomStep);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }

        private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Drag the editor by its header (not the chips, stage or buttons).
            if (!(e.OriginalSource is DependencyObject source) || IsInButton(source) || IsWithin(source, _stage) || IsWithin(source, _scrub))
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

        // ═══ Dev/test hooks ═══

        /// <summary>Replaces the area (source pixels).</summary>
        internal void SetArea(Rect area)
        {
            _area = area;
            Redraw();
        }

        internal Rect AreaPixels => _area;

        /// <summary>Shows the window without loading anything (snapshots).</summary>
        internal void ShowStatic()
        {
            Show();
            ((FrameworkElement)Content).Opacity = 1;
        }

        /// <summary>Video snapshots without a real clip: the transport as it looks mid-play.</summary>
        internal void SetTransportForSnapshot(double position, double duration)
        {
            _duration = duration;
            _position = position;
            _play.Visibility = Visibility.Visible;
            UpdateLayout();
            UpdateTransport();
        }
    }
}
