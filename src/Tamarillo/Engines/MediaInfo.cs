using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Tamarillo.Engines
{
    /// <summary>A stretch of a video, in seconds from its start.</summary>
    public struct TimeRange
    {
        public TimeRange(double start, double end)
        {
            Start = Math.Min(start, end);
            End = Math.Max(start, end);
        }

        public double Start { get; }

        public double End { get; }

        public double Length => End - Start;

        public bool Contains(double seconds) => seconds >= Start && seconds <= End;

        public override string ToString() => FormatTime(Start) + "–" + FormatTime(End);

        /// <summary>"1:05", "12:40", "1:02:03": what people read on a timeline.</summary>
        public static string FormatTime(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }

    /// <summary>What ffmpeg's banner says about a media file.</summary>
    public sealed class MediaInfo
    {
        private static readonly Regex DurationPattern = new Regex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);
        private static readonly Regex VideoPattern = new Regex(@"Stream #\d+:\d+.*?: Video: .*?(?<!0x)\b(\d{2,5})x(\d{2,5})\b", RegexOptions.Compiled);
        private static readonly Regex CodecPattern = new Regex(@"Stream #\d+:\d+.*?: Video: (\w+)", RegexOptions.Compiled);
        private static readonly Regex AudioPattern = new Regex(@"Stream #\d+:\d+.*?: Audio:", RegexOptions.Compiled);
        private static readonly Regex RotatePattern = new Regex(@"(?:rotate\s*:\s*|rotation of\s*)(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);

        public double Duration { get; private set; }

        /// <summary>Display width (rotation applied); 0 if unknown.</summary>
        public int Width { get; private set; }

        public int Height { get; private set; }

        /// <summary>Clockwise turn (0, 90, 180, 270) players must apply to show the frames upright (phone videos).</summary>
        public int Rotation { get; private set; }

        /// <summary>ffmpeg's name for the video codec ("h264", "hevc", "vp9"…); empty if unknown.</summary>
        public string VideoCodec { get; private set; } = string.Empty;

        public bool HasVideo { get; private set; }

        public bool HasAudio { get; private set; }

        /// <summary>Width / height as displayed, 16:9 when unknown.</summary>
        public double Aspect => Width > 0 && Height > 0 ? (double)Width / Height : 16.0 / 9;

        public static MediaInfo Parse(string banner)
        {
            var info = new MediaInfo();
            if (string.IsNullOrEmpty(banner))
            {
                return info;
            }
            Match duration = DurationPattern.Match(banner);
            if (duration.Success)
            {
                info.Duration = int.Parse(duration.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                                + int.Parse(duration.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                                + double.Parse(duration.Groups[3].Value, CultureInfo.InvariantCulture);
            }
            Match video = VideoPattern.Match(banner);
            if (video.Success)
            {
                info.HasVideo = true;
                Match codec = CodecPattern.Match(banner);
                info.VideoCodec = codec.Success ? codec.Groups[1].Value : string.Empty;
                info.Width = int.Parse(video.Groups[1].Value, CultureInfo.InvariantCulture);
                info.Height = int.Parse(video.Groups[2].Value, CultureInfo.InvariantCulture);
                Match rotate = RotatePattern.Match(banner);
                if (rotate.Success)
                {
                    // "rotate: 90" (old tag) is clockwise; "displaymatrix: rotation of -90" is counter-clockwise.
                    double value = double.Parse(rotate.Groups[1].Value, CultureInfo.InvariantCulture);
                    double clockwise = rotate.Value.StartsWith("rotation", StringComparison.Ordinal) ? -value : value;
                    info.Rotation = ((int)Math.Round(clockwise / 90) * 90 % 360 + 360) % 360;
                }
                if (info.Rotation == 90 || info.Rotation == 270)
                {
                    int width = info.Width;
                    info.Width = info.Height;
                    info.Height = width;
                }
            }
            info.HasAudio = AudioPattern.IsMatch(banner);
            return info;
        }
    }
}
