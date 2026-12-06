using System;
using System.Collections.Generic;

namespace SysWeaver.Media
{
    /// <summary>
    /// Renders an image of a sound from its <see cref="AudioAnalysis"/>: the style, palette and details are driven by what the sound is
    /// (tempo, rhythm, energy, key, vocals, voice pitch, production, a short sound effect ...), the shapes by its timelines.
    /// Designed for 16:9 (1280 x 720 looks the best), any size and aspect works.
    /// </summary>
    public static partial class AudioArt
    {
        /// <summary>The visual styles</summary>
        public enum Styles
        {
            /// <summary>Glowing bars on the beat grid (electronic, rhythmic)</summary>
            NeonBars,
            /// <summary>Soft glowing curtains per frequency range (ambient, smooth)</summary>
            Aurora,
            /// <summary>Stacked ridge lines, one per frequency range (acoustic, traditional)</summary>
            Ridges,
            /// <summary>A mirrored loudness silhouette colored by its spectrum (energetic songs)</summary>
            Silhouette,
            /// <summary>Onsets as stars placed by pitch (sparse, plucked)</summary>
            Constellation,
            /// <summary>A glowing spectrogram (short sound effects)</summary>
            Spectrogram,
            /// <summary>The loudness over time as spokes around a ring (rhythmic songs)</summary>
            Halo,
            /// <summary>Frequency ranges as flowing stacked streams (melodic songs)</summary>
            Flow,
            /// <summary>The spectrum over time on an LED dot matrix (percussive electronic music)</summary>
            Pixels,
        }

        /// <summary>
        /// Render an image of a sound
        /// </summary>
        /// <param name="a">The analysis of the sound</param>
        /// <param name="width">The width in pixels</param>
        /// <param name="height">The height in pixels</param>
        /// <param name="style">The style to use, null to pick it from the sound</param>
        /// <returns>The image as 8 bit RGB (width * height * 3 bytes, top row first)</returns>
        public static byte[] RenderRgb(AudioAnalysis a, int width, int height, Styles? style = null)
        {
            //  Small images are rendered larger and scaled down (thin details stay smooth)
            var minSide = Math.Min(width, height);
            var ss = minSide >= 360 ? 1 : Math.Min(6, (360 + minSide - 1) / minSide);
            var w = width * ss;
            var h = height * ss;
            var look = new Look(a, style);
            var img = new Img(w, h);
            new Painter(a, look, img, ss).Paint();
            return img.ToRgb(ss, width, height, look.Seed);
        }

        /// <summary>The visual feature values of a sound (for tuning), ex: "E0.52 R0.71 ..."</summary>
        public static String Describe(AudioAnalysis a)
        {
            var l = new Look(a, null);
            return String.Create(System.Globalization.CultureInfo.InvariantCulture, $"H{(l.Hue % 360 + 360) % 360:0} K{a.KeyTonic}{(a.KeyMinor ? "m" : "")} E{l.Energy:0.00} R{l.Rhythm:0.00} S{l.Smooth:0.00} P{l.Percussive:0.00} N{l.Noisy:0.00} B{l.Bright:0.00} T{l.Tonal:0.00} X{l.Sfx:0.00} I{l.Impulsive:0.00} v{l.Vocal:0.00}");
        }

        /// <summary>The style that would be picked for a sound</summary>
        public static Styles PickStyle(AudioAnalysis a) => new Look(a, null).Style;
    }
}
