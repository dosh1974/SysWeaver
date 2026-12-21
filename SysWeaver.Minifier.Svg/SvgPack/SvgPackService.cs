using SysWeaver.MicroService;

namespace SysWeaver.Minifier
{
    /// <summary>
    /// A service without functionality: add it to the services of an application to serve the embedded web files of this assembly
    /// (svg/svgpack.js, the decoder of <see cref="SvgPack"/> bundles), the static data service serves the web files of every registered service.
    /// </summary>
    /// <example>
    /// In the services configuration:
    /// <code>
    /// { "Type": "SysWeaver.Minifier.SvgPackService, SysWeaver.Minifier.Svg" }
    /// </code>
    /// </example>
    [IsMicroService]
    public sealed class SvgPackService
    {
        /// <inheritdoc />
        public override string ToString() => "[Service] SvgPack (serves svg/svgpack.js)";
    }
}
