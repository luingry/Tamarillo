using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Tamarillo.Engines;
using Tamarillo.Jobs;
using Tamarillo.Native;

namespace Tamarillo.Ui
{
    /// <summary>
    /// A minimized job finished: a green check pops in the bottom-right corner of the screen, just above the
    /// taskbar, with a short chime, and leaves after <c>Badge.Visible</c>, even under the pointer. Clicking it opens the output.
    /// One window, reused; a new completion restarts its timer.
    /// </summary>
    internal sealed class CompletionBadgeWindow : Window
    {
        private readonly IntPtr _hwnd;
        private readonly double _pad;
        private readonly ScaleTransform _scale;
        private readonly Button _disc;
        private readonly DispatcherTimer _timer;
        private Job _job;

        public CompletionBadgeWindow()
        {
            Resources.MergedDictionaries.Add(Theme.Resources);
            double size = Theme.Number("Badge.Size");
            _pad = Theme.Number("Ring.Margin");
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Width = size + 2 * _pad;
            Height = size + 2 * _pad;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            UseLayoutRounding = true;
            Title = "Tamarillo";

            _scale = new ScaleTransform(1, 1, Width / 2, Height / 2);
            _disc = new Button
            {
                Style = Theme.Get<Style>("Tama.RoundButton"),
                Width = size,
                Height = size,
                Background = Theme.Brush("Brush.Success"),
                Effect = Theme.Get<Effect>("Elevation.Popup"),
                Content = new IconView { Icon = "Icon.Check", Width = size * 0.5, Height = size * 0.5, StrokeThickness = 2.4, Foreground = Theme.Brush("Brush.Canvas") },
            };
            _disc.Click += (s, e) => Open();
            var root = new Grid { RenderTransform = _scale, Opacity = 0 };
            root.Children.Add(_disc);
            Content = root;

            _timer = new DispatcherTimer { Interval = Theme.Get<Duration>("Badge.Visible").TimeSpan };
            _timer.Tick += (s, e) => Out();

            _hwnd = new WindowInteropHelper(this).EnsureHandle();
            NativeMethods.MakeToolWindow(_hwnd);
        }

        /// <summary>Shows the badge for <paramref name="job"/> on the monitor around <paramref name="near"/> and plays the chime.</summary>
        public void ShowFor(Job job, NativeMethods.POINT near)
        {
            _job = job;
            string click = job.PrimaryOutput != null && ShellEngine.RunsWhenOpened(job.PrimaryOutput) ? "Clique para mostrar no Explorador" : "Clique para abrir";
            _disc.ToolTip = job.Title + (job.Outputs.Count > 0 ? Environment.NewLine + click : string.Empty);
            if (!IsVisible)
            {
                Show();
            }
            Matrix toDevice = HwndSource.FromHwnd(_hwnd)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            NativeMethods.GetMonitorAt(near, out NativeMethods.RECT work, out _);
            int width = (int)Math.Round(Width * toDevice.M11);
            int height = (int)Math.Round(Height * toDevice.M22);
            int gap = (int)Math.Round(4 * toDevice.M11);
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, work.Right - width - gap, work.Bottom - height - gap, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

            var root = (FrameworkElement)Content;
            root.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Theme.Duration("Motion.Fast")));
            var pop = new DoubleAnimation(0.4, 1, Theme.Duration("Motion.Check")) { EasingFunction = Theme.Ease("Ease.Pop") };
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            Chime.Play();
            _timer.Stop();
            _timer.Start();
        }

        private void Out()
        {
            _timer.Stop();
            var root = (FrameworkElement)Content;
            var fade = new DoubleAnimation(0, Theme.Duration("Motion.Overlay.Out")) { EasingFunction = Theme.Ease("Ease.In") };
            fade.Completed += (s, e) =>
            {
                if (root.Opacity <= 0.01 && !_timer.IsEnabled)
                {
                    Hide();
                }
            };
            root.BeginAnimation(OpacityProperty, fade);
            if (!Theme.Animate)
            {
                Hide();
            }
        }

        private void Open()
        {
            Job job = _job;
            Out();
            if (job == null)
            {
                return;
            }
            if (job.PrimaryOutput != null && File.Exists(job.PrimaryOutput))
            {
                ShellEngine.Open(job.PrimaryOutput);
                return;
            }
            string[] existing = job.Outputs.Where(o => File.Exists(o) || Directory.Exists(o)).ToArray();
            if (existing.Length > 0)
            {
                ShellEngine.Reveal(existing);
            }
        }

        /// <summary>Dev/test hook: the badge's visual content (snapshots).</summary>
        internal FrameworkElement Stage => (FrameworkElement)Content;
    }
}
