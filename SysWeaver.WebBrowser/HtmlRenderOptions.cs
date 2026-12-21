using System;

namespace SysWeaver.WebBrowser
{
    /// <summary>
    /// The options of rendering html to an image with a browser (<see cref="BrowserService"/> as an <see cref="IFormatConverter"/>).
    /// <see cref="ImageConvertOptions"/> works too (its width, height and quality, the rest are the defaults).
    /// </summary>
    public sealed class HtmlRenderOptions
    {
        /// <summary>
        /// The width of the window (viewport) in css pixels
        /// </summary>
        public int Width = 1280;

        /// <summary>
        /// The height of the window (viewport) in css pixels; with <see cref="FullPage"/> the height of the whole page instead (up to <see cref="MaxHeight"/>)
        /// </summary>
        public int Height = 800;

        /// <summary>
        /// The zoom (the device scale factor): the image is <see cref="Width"/> × <see cref="Height"/> times this many pixels, ex: 2 for a sharp
        /// image of a high dpi screen, 0.5 for a small one [0.1, 10]
        /// </summary>
        public double Zoom = 1;

        /// <summary>
        /// The horizontal scroll position in css pixels (the left of the page that is shown)
        /// </summary>
        public int ScrollX;

        /// <summary>
        /// The vertical scroll position in css pixels (the top of the page that is shown)
        /// </summary>
        public int ScrollY;

        /// <summary>
        /// The whole page instead of the window: the height grows to the page's height (up to <see cref="MaxHeight"/>), the scroll position is ignored
        /// </summary>
        public bool FullPage;

        /// <summary>
        /// The largest height of a <see cref="FullPage"/> image in css pixels
        /// </summary>
        public int MaxHeight = 16384;

        /// <summary>
        /// The time in ms to wait after the page has loaded and the network is idle, before the image is taken (ex: for animations or scripts that
        /// draw later); 0 for none
        /// </summary>
        public int Delay;

        /// <summary>
        /// The time in ms without network requests that counts as idle (images, fonts and styles that the page loads); 0 to not wait for it
        /// </summary>
        public int NetworkIdle = 300;

        /// <summary>
        /// The most time in ms to wait for the page to load and the network to be idle (what is there by then is used)
        /// </summary>
        public int LoadTimeout = 10000;

        /// <summary>
        /// The url that relative urls of the html (images, styles, scripts, links) are relative to, null for none (they can't be loaded)
        /// </summary>
        public String BaseUrl;

        /// <summary>
        /// The jpeg quality [1, 100]
        /// </summary>
        public int Quality = 90;

        /// <summary>
        /// The options of a conversion: an <see cref="HtmlRenderOptions"/>, an <see cref="ImageConvertOptions"/> (its width, height and quality),
        /// the same as json, or null for the defaults
        /// </summary>
        public static HtmlRenderOptions Of(Object options)
        {
            if (options is ImageConvertOptions i)
            {
                var o = new HtmlRenderOptions { Quality = i.Quality };
                if (i.Width > 0)
                    o.Width = i.Width;
                if (i.Height > 0)
                    o.Height = i.Height;
                return o;
            }
            return FormatConvertOptions.Of<HtmlRenderOptions>(options);
        }
    }
}
