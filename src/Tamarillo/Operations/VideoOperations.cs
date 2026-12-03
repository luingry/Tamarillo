using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Tamarillo.Core;
using Tamarillo.Engines;

namespace Tamarillo.Operations
{
    /// <summary>Rotates a video clockwise by 90, 180 or 270 degrees (ffmpeg, re-encoded to MP4).</summary>
    internal sealed class VideoRotateOperation : PerFileOperation
    {
        public VideoRotateOperation(int degrees)
        {
            if (degrees != 90 && degrees != 180 && degrees != 270)
            {
                throw new ArgumentOutOfRangeException(nameof(degrees));
            }
            Degrees = degrees;
        }

        internal int Degrees { get; }

        public override string Title => $"Girando {Degrees}°";

        protected override string NameSuffix => " (girado)";

        protected override string TargetExtension(FileItem input) => "mp4";

        protected override Task TransformAsync(FileItem input, string output, OperationContext context, Action<double> progress)
        {
            if (!context.Capabilities.HasFfmpeg)
            {
                throw new OperationException("Instale o FFmpeg para girar vídeos.");
            }
            return FfmpegEngine.RunAsync(context.Capabilities.Ffmpeg, input.Path, output, FfmpegEngine.RotateArguments(Degrees, context.Capabilities), progress, context.Token);
        }
    }

    /// <summary>Keeps one area of the picture (fractions of the upright frame), re-encoded to MP4.</summary>
    internal sealed class VideoCropOperation : PerFileOperation
    {
        public VideoCropOperation(CropRect area)
        {
            if (area.Width <= 0 || area.Height <= 0)
            {
                throw new ArgumentException("Empty crop area.", nameof(area));
            }
            Area = area;
        }

        internal CropRect Area { get; }

        public override string Title => "Cortando vídeo";

        protected override string NameSuffix => " (crop)";

        protected override string TargetExtension(FileItem input) => "mp4";

        protected override async Task TransformAsync(FileItem input, string output, OperationContext context, Action<double> progress)
        {
            Capabilities caps = context.Capabilities;
            if (!caps.HasFfmpeg)
            {
                throw new OperationException("Instale o FFmpeg para cortar vídeos.");
            }
            MediaInfo info = await FfmpegEngine.ProbeAsync(caps.Ffmpeg, input.Path, context.Token).ConfigureAwait(false);
            if (!info.HasVideo || info.Width < 2 || info.Height < 2)
            {
                throw new OperationException("O FFmpeg não encontrou vídeo neste arquivo.");
            }
            PixelRect pixels = Area.ToPixels(info.Width, info.Height, even: true);
            await FfmpegEngine.RunAsync(caps.Ffmpeg, input.Path, output, FfmpegEngine.CropArguments(pixels, caps), progress, context.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the chosen stretches of one video and joins them, in order, into one MP4.</summary>
    internal sealed class VideoTrimOperation : PerFileOperation
    {
        public VideoTrimOperation(IEnumerable<TimeRange> ranges)
        {
            Ranges = Normalize(ranges);
            if (Ranges.Count == 0)
            {
                throw new ArgumentException("No range to keep.", nameof(ranges));
            }
        }

        internal IReadOnlyList<TimeRange> Ranges { get; }

        public override string Title => Ranges.Count == 1 ? "Recortando vídeo" : $"Juntando {Ranges.Count} trechos";

        protected override string NameSuffix => " (trim)";

        protected override string TargetExtension(FileItem input) => "mp4";

        /// <summary>Sorted, overlaps merged, empty stretches dropped.</summary>
        internal static IReadOnlyList<TimeRange> Normalize(IEnumerable<TimeRange> ranges)
        {
            var merged = new List<TimeRange>();
            foreach (TimeRange range in ranges.Where(r => r.Length > 0.05).OrderBy(r => r.Start))
            {
                if (merged.Count > 0 && range.Start <= merged[merged.Count - 1].End)
                {
                    TimeRange last = merged[merged.Count - 1];
                    merged[merged.Count - 1] = new TimeRange(last.Start, Math.Max(last.End, range.End));
                }
                else
                {
                    merged.Add(range);
                }
            }
            return merged;
        }

        protected override async Task TransformAsync(FileItem input, string output, OperationContext context, Action<double> progress)
        {
            Capabilities caps = context.Capabilities;
            if (!caps.HasFfmpeg)
            {
                throw new OperationException("Instale o FFmpeg para recortar vídeos.");
            }
            MediaInfo info = await FfmpegEngine.ProbeAsync(caps.Ffmpeg, input.Path, context.Token).ConfigureAwait(false);
            if (!info.HasVideo)
            {
                throw new OperationException("O FFmpeg não encontrou vídeo neste arquivo.");
            }
            // Stretches past the end (rounding, a shorter real duration) are clipped.
            List<TimeRange> ranges = Ranges
                .Select(r => info.Duration > 0 ? new TimeRange(Math.Min(r.Start, info.Duration), Math.Min(r.End, info.Duration)) : r)
                .Where(r => r.Length > 0.05)
                .ToList();
            if (ranges.Count == 0)
            {
                throw new OperationException("Os trechos escolhidos estão fora do vídeo.");
            }
            string args = FfmpegEngine.TrimArguments(input.Path, ranges, info.HasAudio, caps);
            await FfmpegEngine.RunRawAsync(caps.Ffmpeg, args, output, ranges.Sum(r => r.Length), progress, context.Token).ConfigureAwait(false);
        }
    }
}
