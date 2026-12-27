using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// A service that can redraw an image as an svg (vector) image (API agnostic).
    /// Implemented by the ComfyUI service, used by the <see cref="SvgAgent"/> when the service manager has one.
    /// </summary>
    public interface IAiImageToSvgService
    {
        /// <summary>
        /// True if the service has a model that redraws images as svg (for ComfyUI: an image to svg workflow)
        /// </summary>
        bool HasImageToSvg { get; }

        /// <summary>
        /// Redraw an image as an svg. It takes seconds for a flat picture and can take minutes for a detailed one.
        /// </summary>
        /// <param name="prompt">The source image, the model (null or blank for the service default) and the settings</param>
        /// <param name="cancel">Optional cancellation token</param>
        /// <returns>The svg (image/svg+xml): well formed, without scripts and links to other files</returns>
        /// <exception cref="System.ArgumentNullException">The prompt or the source image is null</exception>
        /// <exception cref="System.Exception">The svg couldn't be created (ex: there is no model or the service failed)</exception>
        Task<MemoryFile> ImageToSvg(ImageToSvgPrompt prompt, CancellationToken cancel = default);
    }

    /// <summary>
    /// An image to redraw as an svg (<see cref="IAiImageToSvgService"/>)
    /// </summary>
    public class ImageToSvgPrompt
    {
        /// <summary>
        /// The image to redraw: the data, or an url as the name
        /// </summary>
        public MemoryFile SourceImage;

        /// <summary>
        /// The model to use (for ComfyUI: the name of an image to svg workflow), null or blank for the service default
        /// </summary>
        public string Model;

        /// <summary>
        /// 0 to 0.3 for logos, icons, diagrams, charts and text, 0.5 to 0.8 for photos, painted or rendered art and natural scenes; negative for the model's default
        /// </summary>
        public double Temperature = -1;

        /// <summary>
        /// The seed, 0 or less for a random one (only makes a difference with a <see cref="Temperature"/> above 0)
        /// </summary>
        public long Seed;

        /// <summary>
        /// The server to use when the service has several (for ComfyUI: 1 is the first server). 0, or a server that isn't online: the service selects one
        /// </summary>
        public int ServerIndex;
    }
}
