using System;
using System.IO;
using System.Media;
using System.Text;

namespace Tamarillo.Ui
{
    /// <summary>
    /// The short "plim" a minimized job plays when it finishes: one soft bell note in the middle register
    /// (G5, with two quieter overtones that fade first), about half a second, at a low level. Synthesized
    /// once into an in-memory WAV, so nothing ships and nothing is read from disk; played asynchronously.
    /// </summary>
    internal static class Chime
    {
        private const int SampleRate = 44100;
        private const double Fundamental = 784; // G5
        private const double Seconds = 0.55;
        private const double Level = 0.2; // of full scale: subtle

        private static SoundPlayer _player;

        public static void Play()
        {
            try
            {
                if (_player == null)
                {
                    _player = new SoundPlayer(new MemoryStream(Wave()));
                    _player.Load();
                }
                _player.Play();
            }
            catch (Exception ex)
            {
                Core.Diagnostics.Log?.Warn("Chime: " + ex.Message);
            }
        }

        /// <summary>16-bit mono PCM WAV bytes of the note.</summary>
        internal static byte[] Wave()
        {
            int samples = (int)(SampleRate * Seconds);
            var stream = new MemoryStream(44 + samples * 2);
            using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + samples * 2);
                writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt "));
                writer.Write(16);
                writer.Write((short)1); // PCM
                writer.Write((short)1); // mono
                writer.Write(SampleRate);
                writer.Write(SampleRate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(samples * 2);
                for (int i = 0; i < samples; i++)
                {
                    double t = (double)i / SampleRate;
                    double attack = Math.Min(1, t / 0.004); // 4 ms: soft, no click
                    double release = Math.Min(1, (Seconds - t) / 0.03); // fades to silence at the end
                    double v = Math.Sin(2 * Math.PI * Fundamental * t) * Math.Exp(-t / 0.16)
                               + 0.32 * Math.Sin(2 * Math.PI * Fundamental * 2 * t) * Math.Exp(-t / 0.07)
                               + 0.1 * Math.Sin(2 * Math.PI * Fundamental * 3.01 * t) * Math.Exp(-t / 0.04);
                    writer.Write((short)Math.Round(v / 1.42 * attack * release * Level * short.MaxValue));
                }
            }
            return stream.ToArray();
        }
    }
}
