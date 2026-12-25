using System;
using System.Collections.Generic;
using System.IO;
using NAudio.Wave;

namespace SysWeaver.Media
{
    /// <summary>
    /// The samples of compressed audio files in memory: mp3, m4a, aac, wma, and what else Windows has a decoder for (ogg and opus need its web media extensions)
    /// </summary>
    public static class AudioDecoder
    {
        /// <summary>
        /// The file extensions that are decoded on every Windows
        /// </summary>
        public static IReadOnlyList<String> Extensions { get; } = [".mp3", ".m4a", ".aac", ".wma"];

        /// <summary>
        /// The mono mix of an audio file
        /// </summary>
        /// <param name="data">The file</param>
        /// <param name="sampleRate">The sample rate of the file</param>
        /// <param name="maxSeconds">At most this much of its start is decoded, 0 or less for all of it</param>
        /// <param name="name">The file's name, used in the errors and as a hint for the format, may be null</param>
        /// <returns>The samples, -1 to 1</returns>
        /// <exception cref="PlatformNotSupportedException">Not on Windows</exception>
        /// <exception cref="ArgumentException">The file is empty or can't be decoded</exception>
        public static float[] ReadMono(byte[] data, out int sampleRate, double maxSeconds = 0, String name = null)
        {
            if (data == null || data.Length == 0)
                throw new ArgumentException("The audio file " + name + " is empty");
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Compressed audio is decoded by Windows");
            try
            {
                using var ms = new MemoryStream(data, false);
                using WaveStream reader = IsMp3(data) ? new Mp3FileReader(ms) : new StreamMediaFoundationReader(ms, null, null, name);
                var source = reader.ToSampleProvider();
                int channels = Math.Max(1, source.WaveFormat.Channels), rate = source.WaveFormat.SampleRate;
                var max = maxSeconds > 0 ? (long)(maxSeconds * rate) : Int64.MaxValue;
                var res = new List<float>((int)Math.Min(max, 1 << 20));
                var block = new float[channels * 8192];
                int kept = 0;
                while (res.Count < max)
                {
                    var n = source.Read(block.AsSpan(kept));
                    if (n <= 0)
                        break;
                    n += kept;
                    var frames = n / channels;
                    for (int f = 0; f < frames && res.Count < max; ++f)
                    {
                        float sum = 0;
                        for (int c = 0; c < channels; ++c)
                            sum += block[f * channels + c];
                        res.Add(sum / channels);
                    }
                    //  (a read can end inside of a frame)
                    kept = n - frames * channels;
                    Array.Copy(block, frames * channels, block, 0, kept);
                }
                if (res.Count == 0)
                    throw new InvalidDataException("it holds no sound");
                sampleRate = rate;
                return res.ToArray();
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Can't decode the audio file " + name + ": " + ex.Message, ex);
            }
        }

        /// <summary>
        /// An ID3 tag or an mpeg audio layer 3 frame at the start (an aac stream has layer 0)
        /// </summary>
        static bool IsMp3(byte[] b)
            => b.Length > 3 && (b[0] == 'I' && b[1] == 'D' && b[2] == '3' || b[0] == 0xff && (b[1] & 0xe6) == 0xe2);
    }
}
