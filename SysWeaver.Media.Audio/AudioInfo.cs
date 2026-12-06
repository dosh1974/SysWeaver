using ImageMagick;
using NAudio.Wave;
using System;
using System.Threading.Tasks;

namespace SysWeaver.Media
{
    /// <summary>The kind of icon rendered for audio files</summary>
    public enum AudioIcons
    {
        /// <summary>An image of the sound, its style and colors from an analysis of the sound (see <see cref="AudioArt"/>), the default</summary>
        Art,
        /// <summary>The classic waveform (an image next to the audio file is used as its background)</summary>
        Waveform,
    }

    /// <summary>
    /// Get information about audio files (using NAudio) and render their icons: an image of the sound (see <see cref="AudioArt"/>) or the classic waveform (see <see cref="Icons"/>)
    /// </summary>
    public static partial class AudioInfo
    {
        /// <summary>
        /// The kind of icon rendered for audio files, <see cref="AudioIcons.Art"/> by default (the ThumbnailService sets it from its params).
        /// Cached icons of another kind are made again (see <see cref="MediaInfo.AudioIconKind"/>).
        /// </summary>
        public static AudioIcons Icons
        {
            get => IconsValue;
            set
            {
                IconsValue = value;
                MediaInfo.AudioIconKind = value.ToString();
            }
        }

        static volatile AudioIcons IconsValue = AudioIcons.Art;

        /// <summary>
        /// Same as <see cref="GetAudioInfo"/>, this is the method that <see cref="MediaInfo"/> finds by reflection (by name) to get the info for audio files.
        /// </summary>
        /// <param name="filename">The audio file name</param>
        /// <param name="width">The width of the icon, 0 or less for no icon</param>
        /// <param name="height">The height of the icon, 0 or less for no icon</param>
        /// <param name="fill">Not used (the icon always has the requested size)</param>
        /// <param name="baseName">The icon is written to baseName + "_Icon.png"</param>
        /// <returns>The media info</returns>
        public static Task<MediaInfo> GetMediaInfo(String filename, int width, int height, bool fill, String baseName)
            => GetAudioInfo(filename, width, height, fill, baseName);

        /// <summary>
        /// Get information about an audio file (using NAudio's AudioFileReader) and optionally render its icon (the kind of icon is set by <see cref="Icons"/>).
        /// The icon is an image of the sound made from an analysis of all of its samples (<see cref="AudioAnalysis"/>, <see cref="AudioArt"/>):
        /// its style and colors follow what the sound is (tempo, rhythm, energy, key, vocals, a short sound effect ...), never its meta data or name.
        /// </summary>
        /// <param name="filename">The audio file name</param>
        /// <param name="width">The width of the icon, 0 or less for no icon</param>
        /// <param name="height">The height of the icon, 0 or less for no icon</param>
        /// <param name="fill">Not used (the icon always has the requested size)</param>
        /// <param name="baseName">The icon is written to baseName + "_Icon.png" (a 24 bit png)</param>
        /// <returns>The media info: <see cref="MediaInfo.Duration"/> (in seconds), <see cref="MediaInfo.Desc"/> (ex: "Stereo @ 44 100 Hz")
        /// and <see cref="MediaInfo.IconFile"/> (if an icon was requested). Width and Height are 0.</returns>
        /// <exception cref="Exception">Exceptions from NAudio if the file can't be read (no exception is caught)</exception>
        public static async Task<MediaInfo> GetAudioInfo(String filename, int width, int height, bool fill, String baseName)
        {
            if (Icons == AudioIcons.Waveform)
            {
                var w = await GetWaveformInfo(filename, width, height, fill, baseName).ConfigureAwait(false);
                w.IconKind = nameof(AudioIcons.Waveform);
                return w;
            }
            MediaInfo info = new MediaInfo
            {
                IconKind = nameof(AudioIcons.Art),
            };
            byte[] rgb;
            using (var str = new AudioFileReader(filename))
            {
                info.Duration = str.TotalTime.TotalSeconds;
                int channelCount = str.WaveFormat.Channels;
                int sampleRate = str.WaveFormat.SampleRate;
                switch (channelCount)
                {
                    case 1:
                        info.Desc = String.Concat("Mono @ ", sampleRate.ToString("# ###"), " Hz");
                        break;
                    case 2:
                        info.Desc = String.Concat("Stereo @ ", sampleRate.ToString("# ###"), " Hz");
                        break;
                    default:
                        info.Desc = String.Concat(channelCount, " channels @ ", sampleRate.ToString("# ###"), " Hz");
                        break;
                }
                if ((width <= 0) || (height <= 0))
                    return info;
                var ch = Math.Max(1, channelCount);
                var analysis = AudioAnalysis.Analyze(b => str.Read(b), sampleRate, ch, str.Length / (4L * ch));
                rgb = AudioArt.RenderRgb(analysis, width, height);
            }
            var iconFilename = baseName + "_Icon.png";
            using (var mi = new MagickImage(MagickColors.Black, (uint)width, (uint)height))
            {
                mi.ImportPixels(rgb, new PixelImportSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
                mi.Format = MagickFormat.Png24;
                await mi.WriteAsync(iconFilename).ConfigureAwait(false);
            }
            info.IconFile = iconFilename;
            return info;
        }
    }
}
