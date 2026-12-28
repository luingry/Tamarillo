using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;
using System.Windows.Threading;
using Tamarillo.Engines;
using Tamarillo.Jobs;
using Tamarillo.Native;

namespace Tamarillo.Ui
{
    /// <summary>
    /// One job as a progress ring at the spot where the wheel was opened. Running: the ring fills around the
    /// action icon and the percentage; hovering shows cancel (top-left) and minimize (top-right) on the rim.
    /// Done: the disc turns into a green check (click = open the output) with the output name in a pill under
    /// it (click = open, folder = show in Explorer), then leaves by itself. Failed: alert disc and the reason.
    /// Dragging anywhere that is not a button moves it. Never takes focus, never in Alt+Tab, stays on top;
    /// transparent pixels let clicks through.
    /// </summary>
    internal sealed class ProgressRingWindow : Window
    {
        private readonly IntPtr _hwnd;
        private readonly double _size, _stroke, _margin;
        private readonly Point _ringCenter;
        private readonly ScaleTransform _scale;
        private readonly Path _arc;
        private readonly RotateTransform _arcSpin = new RotateTransform();
        private readonly Grid _running;
        private readonly TextBlock _percent;
        private readonly Button _doneDisc;
        private readonly ScaleTransform _doneScale = new ScaleTransform(1, 1);
        private readonly Grid _failedDisc;
        private readonly Grid _disc;
        private readonly Button _cancel;
        private readonly Button _minimize;
        private readonly Border _pill;
        private readonly Button _titleLink;
        private readonly TextBlock _titleText;
        private readonly Button _detailLink;
        private readonly TextBlock _detailText;
        private readonly DispatcherTimer _autoDismiss;
        private bool _holdOnHover;
        private bool _spinning;
        private bool _leaving;
        private bool _finishedShown;

        public ProgressRingWindow(Job job)
        {
            Job = job;
            Resources.MergedDictionaries.Add(Theme.Resources);
            _size = Theme.Number("Ring.Size");
            _stroke = Theme.Number("Ring.Stroke");
            _margin = Theme.Number("Ring.Margin");
            double pillWidth = Theme.Number("Ring.PillWidth");
            double button = Theme.Number("Ring.Button");
            double ringArea = _size + 2 * _margin;
            double width = Math.Max(pillWidth, ringArea);
            _ringCenter = new Point(width / 2, ringArea / 2);

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Height;
            Width = width;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            UseLayoutRounding = true;
            Title = "Tamarillo";

            // ── Disc ──
            double inset = 4;
            double radius = _size / 2 - inset - _stroke / 2;
            _arc = new Path
            {
                Stroke = Theme.Brush("Brush.Accent"),
                StrokeThickness = _stroke,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _arcSpin,
                Width = _size,
                Height = _size,
            };
            _percent = new TextBlock
            {
                Style = Theme.Get<Style>("Tama.Text.Label"),
                Foreground = Theme.Brush("Brush.Text.Secondary"),
                Margin = new Thickness(0, 1, 0, 0),
            };
            var center = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            center.Children.Add(new IconView
            {
                Icon = job.Node.Icon,
                Width = Theme.Number("Ring.Icon"),
                Height = Theme.Number("Ring.Icon"),
                Foreground = Theme.Brush("Brush.Text.Primary"),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            center.Children.Add(_percent);
            _running = new Grid();
            _running.Children.Add(new Ellipse
            {
                Stroke = Theme.Brush("Brush.Surface4"),
                StrokeThickness = _stroke,
                Margin = new Thickness(inset),
            });
            _running.Children.Add(_arc);
            _running.Children.Add(center);

            _doneDisc = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = _size,
                Height = _size,
                Background = Theme.Brush("Brush.Success"),
                Visibility = Visibility.Collapsed,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _doneScale,
                Content = new IconView { Icon = "Icon.Check", Width = 30, Height = 30, StrokeThickness = 2.4, Foreground = Theme.Brush("Brush.Canvas") },
            };
            _doneDisc.Click += (s, e) => OpenOutput();

            _failedDisc = new Grid { Visibility = Visibility.Collapsed };
            _failedDisc.Children.Add(new Ellipse { Fill = Theme.Brush("Brush.Danger.Soft") });
            _failedDisc.Children.Add(new IconView { Icon = "Icon.Alert", Width = 28, Height = 28, Foreground = Theme.Brush("Brush.Danger") });

            _disc = new Grid { Width = _size, Height = _size };
            _disc.Children.Add(new Ellipse { Fill = Theme.Brush("Brush.Tama.Hub"), Effect = Theme.Get<Effect>("Elevation.Popup") });
            _disc.Children.Add(_running);
            _disc.Children.Add(_failedDisc);
            _disc.Children.Add(_doneDisc);

            // ── Rim buttons ──
            _cancel = RimButton("Icon.Close", "Cancelar");
            _cancel.Click += (s, e) => OnCancelOrClose();
            _minimize = RimButton("Icon.Minimize", "Minimizar (continua em segundo plano)");
            _minimize.Click += (s, e) => Minimize();

            var ring = new Canvas { Width = ringArea, Height = ringArea, Background = null };
            Canvas.SetLeft(_disc, _margin);
            Canvas.SetTop(_disc, _margin);
            ring.Children.Add(_disc);
            double rim = _size / 2 + 6; // on the corners, clear of the arc
            Place(ring, _cancel, Polar(rim, -135), button, ringArea);
            Place(ring, _minimize, Polar(rim, -45), button, ringArea);

            // ── Result pill ──
            _titleText = new TextBlock { Style = Theme.Get<Style>("Text.BodyStrong"), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center };
            _titleLink = new Button { Style = Theme.Get<Style>("Tama.Link"), Content = _titleText, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
            _titleLink.Click += (s, e) => OpenOutput();
            _detailText = new TextBlock { Style = Theme.Get<Style>("Text.Caption"), TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
            _detailLink = new Button { Style = Theme.Get<Style>("Tama.Link"), Content = _detailText, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(0, 2, 0, 0) };
            _detailLink.Click += (s, e) => RevealOutput();
            var pillContent = new StackPanel();
            pillContent.Children.Add(_titleLink);
            pillContent.Children.Add(_detailLink);
            _pill = new Border
            {
                Style = Theme.Get<Style>("Tama.Card"),
                Padding = new Thickness(14, 8, 14, 9),
                Margin = new Thickness(14, -_margin + 8, 14, 14),
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = pillWidth - 28,
                Child = pillContent,
                Visibility = Visibility.Collapsed,
            };

            var root = new StackPanel();
            ring.HorizontalAlignment = HorizontalAlignment.Center;
            root.Children.Add(ring);
            root.Children.Add(_pill);
            _scale = new ScaleTransform(1, 1, _ringCenter.X, _ringCenter.Y);
            root.RenderTransform = _scale;
            root.Opacity = 0;
            Content = root;

            _autoDismiss = new DispatcherTimer();
            _autoDismiss.Tick += (s, e) => Leave();
            MouseEnter += (s, e) =>
            {
                if (_holdOnHover)
                {
                    _autoDismiss.Stop();
                }
                FadeButtons(1);
            };
            MouseLeave += (s, e) =>
            {
                FadeButtons(0);
                if (IsFinished && !_leaving && _holdOnHover)
                {
                    _autoDismiss.Start();
                }
            };
            PreviewMouseLeftButtonDown += OnPreviewMouseDown;

            _hwnd = new WindowInteropHelper(this).EnsureHandle();
            NativeMethods.MakeToolWindow(_hwnd);
            job.PropertyChanged += OnJobChanged;
            Update();
        }

        public Job Job { get; }

        /// <summary>Hidden by the minimize button; the job keeps running.</summary>
        public bool IsMinimized { get; private set; }

        /// <summary>Where the ring's centre is, in physical screen pixels.</summary>
        public NativeMethods.POINT Anchor { get; private set; }

        /// <summary>The job finished successfully while the ring was minimized (show the corner badge).</summary>
        public event Action<ProgressRingWindow> CompletedWhileMinimized;

        /// <summary>The ring is gone for good (closed after its exit animation).</summary>
        public event Action<ProgressRingWindow> Gone;

        private bool IsFinished => Job.State == JobState.Done || Job.State == JobState.Failed;

        /// <summary>Shows the ring centred on <paramref name="anchor"/> (physical pixels), kept on its monitor.</summary>
        public void ShowAt(NativeMethods.POINT anchor)
        {
            Show();
            MoveTo(anchor);
            Enter();
            if (IsFinished)
            {
                ShowFinished(animate: true);
            }
        }

        private void MoveTo(NativeMethods.POINT anchor)
        {
            Matrix toDevice = HwndSource.FromHwnd(_hwnd)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            double scale = toDevice.M11;
            NativeMethods.GetMonitorAt(anchor, out NativeMethods.RECT work, out _);
            int half = (int)Math.Ceiling((_size / 2 + 6) * scale);
            int x = Math.Max(work.Left + half, Math.Min(work.Right - half, anchor.X));
            int y = Math.Max(work.Top + half, Math.Min(work.Bottom - half, anchor.Y));
            Anchor = new NativeMethods.POINT { X = x, Y = y };
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST,
                x - (int)Math.Round(_ringCenter.X * scale), y - (int)Math.Round(_ringCenter.Y * scale), 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        private void Enter()
        {
            var root = (FrameworkElement)Content;
            Duration duration = Theme.Duration("Motion.Overlay.In");
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Theme.Duration("Motion.Normal")));
            var pop = new DoubleAnimation(0.6, 1, duration) { EasingFunction = Theme.Ease("Ease.Pop") };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        /// <summary>Hides the ring; the job keeps running and a corner badge reports when it is done.</summary>
        public void Minimize()
        {
            if (IsMinimized || _leaving)
            {
                return;
            }
            IsMinimized = true;
            AnimateOut(() =>
            {
                if (IsMinimized)
                {
                    Hide();
                }
            });
        }

        /// <summary>Brings a minimized ring back where it was (a failure must be read).</summary>
        public void Restore()
        {
            if (!IsMinimized)
            {
                return;
            }
            IsMinimized = false;
            Show();
            MoveTo(Anchor);
            Enter();
        }

        public void Leave()
        {
            if (_leaving)
            {
                return;
            }
            _leaving = true;
            _autoDismiss.Stop();
            Job.PropertyChanged -= OnJobChanged;
            if (!IsVisible)
            {
                Finish();
                return;
            }
            AnimateOut(Finish);
        }

        private void Finish()
        {
            _arcSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            Close();
            Gone?.Invoke(this);
        }

        private void AnimateOut(Action then)
        {
            var root = (FrameworkElement)Content;
            Duration duration = Theme.Duration("Motion.Overlay.Out");
            IEasingFunction ease = Theme.Ease("Ease.In");
            var fade = new DoubleAnimation(0, duration) { EasingFunction = ease };
            bool done = false;
            void Complete()
            {
                if (!done)
                {
                    done = true;
                    then();
                }
            }
            fade.Completed += (s, e) => Complete();
            root.BeginAnimation(OpacityProperty, fade);
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, duration) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.85, duration) { EasingFunction = ease });
            if (!Theme.Animate)
            {
                Complete();
            }
        }

        private void OnJobChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(Job.State))
            {
                Update();
                return;
            }
            switch (Job.State)
            {
                case JobState.Cancelled:
                    Leave();
                    break;
                case JobState.Done when IsMinimized:
                    CompletedWhileMinimized?.Invoke(this);
                    Leave();
                    break;
                case JobState.Failed when IsMinimized:
                    Restore();
                    ShowFinished(animate: true);
                    break;
                case JobState.Done:
                case JobState.Failed:
                    ShowFinished(animate: true);
                    break;
                default:
                    Update();
                    break;
            }
        }

        private void Update()
        {
            _disc.ToolTip = Job.Title + Environment.NewLine + Job.Detail;
            if (IsFinished)
            {
                return;
            }
            double radius = _size / 2 - 4 - _stroke / 2;
            var c = new Point(_size / 2, _size / 2);
            if (Job.Progress < 0)
            {
                _percent.Visibility = Visibility.Collapsed;
                if (!_spinning)
                {
                    _spinning = true;
                    _arc.Data = RadialGeometry.Arc(c, radius, 0.25);
                    if (Theme.Animate)
                    {
                        _arcSpin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
                    }
                }
                return;
            }
            if (_spinning)
            {
                _spinning = false;
                _arcSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                _arcSpin.Angle = 0;
            }
            _percent.Visibility = Visibility.Visible;
            _percent.Text = Math.Floor(Job.Progress * 100) + "%";
            _arc.Data = RadialGeometry.Arc(c, radius, Math.Max(0.02, Job.Progress));
        }

        private void ShowFinished(bool animate)
        {
            if (_finishedShown)
            {
                return;
            }
            _finishedShown = true;
            _spinning = false;
            _arcSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            _disc.ToolTip = null;
            _minimize.Visibility = Visibility.Collapsed;
            _cancel.ToolTip = "Fechar";
            bool done = Job.State == JobState.Done;
            Duration fast = animate ? Theme.Duration("Motion.Fast") : new Duration(TimeSpan.Zero);
            _running.BeginAnimation(OpacityProperty, new DoubleAnimation(0, fast));
            FrameworkElement disc = done ? (FrameworkElement)_doneDisc : _failedDisc;
            disc.Visibility = Visibility.Visible;
            if (animate)
            {
                var pop = new DoubleAnimation(0.4, 1, Theme.Duration("Motion.Check")) { EasingFunction = Theme.Ease("Ease.Pop") };
                _doneScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                _doneScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                disc.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, fast));
            }

            _titleText.Text = Job.Title;
            _detailText.Text = Job.Detail;
            bool hasOutput = done && Job.Outputs.Count > 0;
            _titleLink.IsHitTestVisible = hasOutput;
            _detailLink.IsHitTestVisible = hasOutput;
            _doneDisc.IsHitTestVisible = hasOutput;
            _titleLink.ToolTip = hasOutput ? (Job.PrimaryOutput != null && !ShellEngine.RunsWhenOpened(Job.PrimaryOutput) ? "Abrir" : "Mostrar no Explorador") : null;
            _doneDisc.ToolTip = _titleLink.ToolTip;
            _detailLink.ToolTip = hasOutput ? "Mostrar no Explorador" : null;
            if (!done)
            {
                _detailText.TextWrapping = TextWrapping.Wrap;
                _detailText.TextTrimming = TextTrimming.CharacterEllipsis;
                _detailText.MaxHeight = 50;
                _detailText.ToolTip = Job.Detail;
            }
            _pill.Visibility = Visibility.Visible;
            if (animate)
            {
                _pill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Theme.Duration("Motion.Normal")));
            }
            // Real time, not a motion token: reading time stays when Windows animations are off.
            string dismiss = !done ? "Ring.AutoDismiss.Failed" : Job.Node.Operation.IsInstant ? "Ring.AutoDismiss.Instant" : "Ring.AutoDismiss";
            _autoDismiss.Interval = Theme.Get<Duration>(dismiss).TimeSpan;
            // A success leaves on time even under the pointer; only a failure waits while hovered, to be read.
            _holdOnHover = !done;
            if (done || !IsMouseOver)
            {
                _autoDismiss.Start();
            }
        }

        private void OnCancelOrClose()
        {
            if (IsFinished)
            {
                Leave();
            }
            else
            {
                Job.Cancel();
            }
        }

        private void OpenOutput()
        {
            if (Job.PrimaryOutput != null && File.Exists(Job.PrimaryOutput))
            {
                ShellEngine.Open(Job.PrimaryOutput);
            }
            else
            {
                RevealOutput();
            }
        }

        private void RevealOutput()
        {
            string[] existing = Job.Outputs.Where(o => File.Exists(o) || Directory.Exists(o)).ToArray();
            if (existing.Length > 0)
            {
                ShellEngine.Reveal(existing);
            }
        }

        private void FadeButtons(double to)
        {
            Duration duration = Theme.Duration(to > 0 ? "Motion.Fast" : "Motion.Normal");
            _cancel.BeginAnimation(OpacityProperty, new DoubleAnimation(to, duration));
            _minimize.BeginAnimation(OpacityProperty, new DoubleAnimation(to, duration));
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            for (DependencyObject node = e.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ButtonBase)
                {
                    return;
                }
                if (node == this)
                {
                    break;
                }
            }
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                return;
            }
            Matrix toDevice = HwndSource.FromHwnd(_hwnd)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            Point topLeft = PointToScreen(new Point(0, 0));
            Anchor = new NativeMethods.POINT
            {
                X = (int)Math.Round(topLeft.X + _ringCenter.X * toDevice.M11),
                Y = (int)Math.Round(topLeft.Y + _ringCenter.Y * toDevice.M22),
            };
        }

        private Button RimButton(string icon, string tip)
        {
            double size = Theme.Number("Ring.ButtonIcon");
            return new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Background = Theme.Brush("Brush.Surface3"),
                ToolTip = tip,
                Opacity = 0,
                Effect = Theme.Get<Effect>("Elevation.Popup"),
                Content = new IconView { Icon = icon, Width = size, Height = size, StrokeThickness = 2, Foreground = Theme.Brush("Brush.Text.Secondary") },
            };
        }

        private static void Place(Canvas canvas, FrameworkElement element, Vector offset, double size, double area)
        {
            Canvas.SetLeft(element, area / 2 + offset.X - size / 2);
            Canvas.SetTop(element, area / 2 + offset.Y - size / 2);
            canvas.Children.Add(element);
        }

        private static Vector Polar(double radius, double degrees)
        {
            double a = degrees * Math.PI / 180;
            return new Vector(radius * Math.Cos(a), radius * Math.Sin(a));
        }

        /// <summary>Dev/test hook: the ring's visual content (snapshots).</summary>
        internal FrameworkElement Stage => (FrameworkElement)Content;

        /// <summary>Dev/test hook: rim buttons visible as on hover (snapshots).</summary>
        internal void ShowButtonsForSnapshot() => FadeButtons(1);
    }
}
