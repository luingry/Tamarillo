using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tamarillo.Operations;

namespace Tamarillo.Engines
{
    /// <summary>
    /// Optional ffmpeg backend (detected, never bundled): the formats Media Foundation lacks (MKV, WebM, GIF,
    /// MOV, AVI, OGG, Opus, AIFF, WebP/AVIF images) and a fallback when MF refuses a file. Runs at below-normal
    /// priority with progress parsed from <c>-progress pipe:1</c>; cancelling kills the process.
    /// </summary>
    internal static class FfmpegEngine
    {
        /// <summary>Goes before every <c>-i</c>: a media file may only lead ffmpeg to other files, never to an address.</summary>
        private const string LocalOnly = "-protocol_whitelist file,pipe ";

        private static readonly Regex DurationPattern = new Regex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Compiled);

        /// <summary>Encoding arguments for a target, or null if this ffmpeg build cannot produce it.</summary>
        public static string ArgumentsFor(string ext, Capabilities caps, int maxHeight = 0, VideoProfile profile = VideoProfile.None)
        {
            string h264 = H264(caps, VideoProfile.None, 0);
            string aac = "-c:a aac -b:a 160k";
            string scale = maxHeight > 0 ? $"-vf \"scale=-2:'min({maxHeight},ih)'\" " : string.Empty;
            switch (ext)
            {
                case "mp4":
                    string audio = profile == VideoProfile.Efficiency ? "-c:a aac -b:a 96k" : aac;
                    return scale + H264(caps, profile, maxHeight) + " -pix_fmt yuv420p " + audio + " -movflags +faststart";
                case "mov":
                    return h264 + " -pix_fmt yuv420p " + aac;
                case "mkv":
                    // Matroska takes nearly any codec: remux losslessly.
                    return "-map 0 -c copy";
                case "webm":
                    return caps.FfmpegHas("libvpx-vp9") && caps.FfmpegHas("libopus")
                        ? "-c:v libvpx-vp9 -crf 32 -b:v 0 -row-mt 1 -deadline good -cpu-used 4 -c:a libopus -b:a 128k"
                        : null;
                case "avi":
                    return "-c:v mpeg4 -q:v 4 " + (caps.FfmpegHas("libmp3lame") ? "-c:a libmp3lame -q:a 4" : "-c:a pcm_s16le");
                case "wmv":
                    return "-c:v wmv2 -b:v 4M -c:a wmav2 -b:a 192k";
                case "gif":
                    return "-vf \"fps=12,scale='min(640,iw)':-2:flags=lanczos,split[a][b];[a]palettegen=max_colors=128[p];[b][p]paletteuse=dither=bayer:bayer_scale=4\" -loop 0";
                case "mp3":
                    return caps.FfmpegHas("libmp3lame") ? "-vn -c:a libmp3lame -q:a 2" : null;
                case "m4a":
                    return "-vn " + aac;
                case "wav":
                    return "-vn -c:a pcm_s16le";
                case "flac":
                    return "-vn -c:a flac";
                case "ogg":
                    return caps.FfmpegHas("libvorbis") ? "-vn -c:a libvorbis -q:a 5" : null;
                case "opus":
                    return caps.FfmpegHas("libopus") ? "-vn -c:a libopus -b:a 128k" : null;
                case "aiff":
                    return "-vn -c:a pcm_s16be";
                case "wma":
                    return "-vn -c:a wmav2 -b:a 192k";
                case "webp":
                    return caps.FfmpegHas("libwebp") ? "-frames:v 1 -c:v libwebp -quality 85" : null;
                case "avif":
                    return caps.FfmpegHas("libsvtav1") ? "-frames:v 1 -c:v libsvtav1 -crf 30 -still-picture 1"
                        : caps.FfmpegHas("libaom-av1") ? "-frames:v 1 -c:v libaom-av1 -crf 30 -still-picture 1" : null;
                case "png":
                    return "-frames:v 1";
                default:
                    return null;
            }
        }

        /// <summary>
        /// Animated GIF → MP4: H.264 with yuv420p needs even dimensions, and a GIF has no audio to encode.
        /// Transparent pixels come out black (yuv420p has no alpha).
        /// </summary>
        public static string AnimationToMp4(Capabilities caps) =>
            "-vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" " + H264(caps, VideoProfile.None, 0) + " -pix_fmt yuv420p -an -movflags +faststart";

        /// <summary>
        /// H.264 settings for a compression profile. x264 uses the slow preset for both profiles (smaller files
        /// at the same quality); the bitrate-driven fallbacks size the stream by output height.
        /// </summary>
        private static string H264(Capabilities caps, VideoProfile profile, int maxHeight)
        {
            if (caps.FfmpegHas("libx264"))
            {
                switch (profile)
                {
                    case VideoProfile.Quality: return "-c:v libx264 -preset slow -crf 21";
                    case VideoProfile.Efficiency: return "-c:v libx264 -preset slow -crf 28";
                    default: return "-c:v libx264 -preset medium -crf 23";
                }
            }
            if (caps.FfmpegHas("h264_mf"))
            {
                return "-c:v h264_mf -b:v " + (profile == VideoProfile.None ? "5M" : (MediaFoundationEngine.Bitrate(profile, maxHeight) / 1000) + "k");
            }
            return profile == VideoProfile.Efficiency ? "-c:v mpeg4 -q:v 6" : "-c:v mpeg4 -q:v 3";
        }

        /// <summary>Rotation clockwise by 90, 180 or 270 degrees, re-encoded to H.264/AAC MP4 (players ignore rotation flags too often).</summary>
        public static string RotateArguments(int degrees, Capabilities caps)
        {
            string filter = degrees == 90 ? "transpose=1" : degrees == 270 ? "transpose=2" : "hflip,vflip";
            return $"-vf \"{filter}\" " + H264(caps, VideoProfile.None, 0) + " -pix_fmt yuv420p -c:a aac -b:a 160k -movflags +faststart";
        }

        /// <summary>
        /// Keeps <paramref name="area"/> of the upright picture (ffmpeg applies a phone's rotation tag before the
        /// filter, so the area is in display coordinates), re-encoded to H.264/AAC MP4.
        /// </summary>
        public static string CropArguments(PixelRect area, Capabilities caps) =>
            $"-vf \"crop={area.Width}:{area.Height}:{area.X}:{area.Y}\" " + H264(caps, VideoProfile.None, 0) + " -pix_fmt yuv420p -c:a aac -b:a 160k -movflags +faststart";

        /// <summary>
        /// Inputs and encoding for keeping <paramref name="ranges"/> of one video, joined in order. Each range is
        /// its own input seeked with <c>-ss</c>/<c>-t</c> (fast, and frame-accurate when re-encoding), so only the
        /// kept stretches are decoded; two or more are joined with the concat filter.
        /// </summary>
        public static string TrimArguments(string input, IReadOnlyList<TimeRange> ranges, bool hasAudio, Capabilities caps)
        {
            var args = new StringBuilder();
            foreach (TimeRange range in ranges)
            {
                args.Append(LocalOnly).Append("-ss ").Append(Seconds(range.Start)).Append(" -t ").Append(Seconds(range.Length)).Append(" -i \"").Append(input).Append("\" ");
            }
            if (ranges.Count == 1)
            {
                args.Append("-map 0:v:0 ").Append(hasAudio ? "-map 0:a:0 " : string.Empty);
            }
            else
            {
                args.Append("-filter_complex \"");
                for (int i = 0; i < ranges.Count; i++)
                {
                    args.Append('[').Append(i).Append(":v:0]");
                    if (hasAudio)
                    {
                        args.Append('[').Append(i).Append(":a:0]");
                    }
                }
                args.Append("concat=n=").Append(ranges.Count).Append(":v=1:a=").Append(hasAudio ? 1 : 0).Append(hasAudio ? "[v][a]\" " : "[v]\" ");
                args.Append("-map \"[v]\" ").Append(hasAudio ? "-map \"[a]\" " : string.Empty);
            }
            args.Append(H264(caps, VideoProfile.None, 0)).Append(" -pix_fmt yuv420p ");
            args.Append(hasAudio ? "-c:a aac -b:a 160k " : "-an ");
            args.Append("-movflags +faststart");
            return args.ToString();
        }

        public static string Seconds(double seconds) => Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>Duration, display size (rotation applied) and audio presence, read from ffmpeg's banner.</summary>
        public static async Task<MediaInfo> ProbeAsync(string ffmpeg, string path, CancellationToken token)
        {
            string banner = await CaptureAsync(ffmpeg, $"-hide_banner -nostdin {LocalOnly}-i \"{path}\"", token).ConfigureAwait(false);
            return MediaInfo.Parse(banner);
        }

        /// <summary>
        /// A light copy for previewing (trim editor): upright, at most <paramref name="height"/> px tall, H.264 with a
        /// keyframe every half second so seeking is instant, quick to decode. Written to a temp path and moved to
        /// <paramref name="output"/> when complete; returns false when ffmpeg could not make it.
        /// </summary>
        public static async Task<bool> PreviewCopyAsync(string ffmpeg, string path, string output, int height, CancellationToken token)
        {
            string temp = output + ".part.mp4";
            try
            {
                await CaptureAsync(ffmpeg,
                    $"-hide_banner -nostdin -y -hwaccel auto {LocalOnly}-i \"{path}\" -map 0:v:0 -map 0:a:0? -sn -dn " +
                    $"-vf \"scale=-2:'min({height},ih)':flags=fast_bilinear,format=yuv420p\" -c:v libx264 -preset ultrafast -tune fastdecode -crf 30 -g 15 -keyint_min 15 " +
                    $"-c:a aac -b:a 96k -ac 2 -movflags +faststart \"{temp}\"", token).ConfigureAwait(false);
                if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
                {
                    return false;
                }
                File.Delete(output);
                File.Move(temp, output);
                return true;
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                }
            }
        }

        /// <summary>One frame at <paramref name="seconds"/>, <paramref name="height"/> px tall, as JPEG bytes (null if none).</summary>
        public static async Task<byte[]> FrameAsync(string ffmpeg, string path, double seconds, int height, CancellationToken token)
        {
            string temp = Path.Combine(Path.GetTempPath(), "~tamarillo-frame-" + Guid.NewGuid().ToString("N") + ".jpg");
            try
            {
                await CaptureAsync(ffmpeg, $"-hide_banner -nostdin -y {LocalOnly}-ss {Seconds(seconds)} -i \"{path}\" -frames:v 1 -vf \"scale=-2:{height}\" -q:v 4 \"{temp}\"", token).ConfigureAwait(false);
                return File.Exists(temp) ? File.ReadAllBytes(temp) : null;
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                }
            }
        }

        /// <summary>Runs ffmpeg to completion at below-normal priority and returns its stderr (ffmpeg's log).</summary>
        private static async Task<string> CaptureAsync(string ffmpeg, string args, CancellationToken token)
        {
            var info = new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var log = new StringBuilder();
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var process = new Process { StartInfo = info, EnableRaisingEvents = true })
            {
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data != null)
                    {
                        lock (log)
                        {
                            log.AppendLine(e.Data);
                        }
                    }
                };
                process.OutputDataReceived += (s, e) => { };
                process.Exited += (s, e) => exited.TrySetResult(0);
                process.Start();
                using (ProcessTree tree = ProcessTree.Of(process))
                {
                    try
                    {
                        process.PriorityClass = ProcessPriorityClass.BelowNormal;
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    process.BeginErrorReadLine();
                    process.BeginOutputReadLine();
                    using (token.Register(tree.End))
                    {
                        await exited.Task.ConfigureAwait(false);
                    }
                    process.WaitForExit();
                    token.ThrowIfCancellationRequested();
                }
            }
            lock (log)
            {
                return log.ToString();
            }
        }

        public static Task RunAsync(string ffmpeg, string input, string output, string arguments, Action<double> progress, CancellationToken token) =>
            RunRawAsync(ffmpeg, $"{LocalOnly}-i \"{input}\" {arguments}", output, 0, progress, token);

        /// <summary>
        /// Runs ffmpeg with <paramref name="arguments"/> holding the inputs (<c>-i</c>) and encoding. Progress is
        /// measured against <paramref name="outputSeconds"/>, or the first input's duration when that is 0.
        /// </summary>
        public static async Task RunRawAsync(string ffmpeg, string arguments, string output, double outputSeconds, Action<double> progress, CancellationToken token)
        {
            string args = $"-hide_banner -nostdin -y {arguments} -progress pipe:1 -nostats \"{output}\"";
            var info = new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            double duration = outputSeconds;
            var tail = new Queue<string>();
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var process = new Process { StartInfo = info, EnableRaisingEvents = true })
            {
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null)
                    {
                        return;
                    }
                    lock (tail)
                    {
                        tail.Enqueue(e.Data);
                        if (tail.Count > 12)
                        {
                            tail.Dequeue();
                        }
                    }
                    if (duration <= 0)
                    {
                        Match match = DurationPattern.Match(e.Data);
                        if (match.Success)
                        {
                            duration = int.Parse(match.Groups[1].Value) * 3600 + int.Parse(match.Groups[2].Value) * 60
                                       + double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                        }
                    }
                };
                process.OutputDataReceived += (s, e) =>
                {
                    // out_time_us=12345678 (out_time_ms is also microseconds, historically misnamed).
                    if (e.Data != null && duration > 0 && e.Data.StartsWith("out_time_us=", StringComparison.Ordinal)
                        && long.TryParse(e.Data.Substring(12), out long micros) && micros > 0)
                    {
                        progress?.Invoke(Math.Min(0.999, micros / 1_000_000.0 / duration));
                    }
                };
                process.Exited += (s, e) => exited.TrySetResult(0);

                process.Start();
                using (ProcessTree tree = ProcessTree.Of(process))
                {
                    try
                    {
                        process.PriorityClass = ProcessPriorityClass.BelowNormal;
                    }
                    catch (InvalidOperationException)
                    {
                        // Already exited.
                    }
                    process.BeginErrorReadLine();
                    process.BeginOutputReadLine();

                    using (token.Register(tree.End))
                    {
                        await exited.Task.ConfigureAwait(false);
                    }
                    process.WaitForExit(); // flush async readers
                }
                token.ThrowIfCancellationRequested();
                if (process.ExitCode != 0)
                {
                    string detail;
                    lock (tail)
                    {
                        detail = string.Join(" | ", tail);
                    }
                    Core.Diagnostics.Log?.Warn($"ffmpeg exit {process.ExitCode}: {detail}");
                    throw new OperationException("O ffmpeg não conseguiu converter este arquivo.");
                }
            }
            progress?.Invoke(1);
        }
    }
}
