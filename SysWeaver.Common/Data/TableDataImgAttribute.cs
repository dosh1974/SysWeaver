using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Format values as:
    /// A clickable image link.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataImgAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// A clickable image.
        /// </summary>
        /// <param name="imgUrlFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// Image alignment can (optionally) be controlled by prefixing (the evaluated) url with:
        /// '-' for left alignment.
        /// '*' for center alignment (default).
        /// '+' for right alignment.
        /// </param>
        /// <param name="urlFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The image url (after formatting). 
        /// The target for the link can (optionally) be controlled by prefixing (the evaluated) url with:
        /// '+' open in a new tab: "_blank" (default).
        /// '*' open in same frame: "_self".
        /// '^' open in same window: "_top".
        /// '-' open in parent frame: "_parent".
        /// </param>
        /// <param name="titleFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The image url (after formatting). 
        /// {3} = The url (after formatting). 
        /// </param>
        /// <param name="maxWidth">If greater than 0, set the max-width property</param>
        /// <param name="maxHeight">If greater than 0, set the max-height property</param>
        /// <param name="relativeUrlPrefix">If this is non-empty AND the url value is a non-absolute url, the prefix is added to the relative url</param>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100] (clamped): 0 is square, 100 is round (a circle for a square image),
        /// the border-radius is rounding * 0.5%. Ex: 100 for a user picture</param>
        /// <param name="border">The width of a border around the image in px [0, 8] (clamped, scaled with the text size), 0 for none: a line in the theme's
        /// border colour that gets 1 px wider and stronger while the image link is hovered. Ex: 1 for a user picture (the look of the app's user menu)</param>
        public TableDataImgAttribute(String imgUrlFormat = "{0}", String urlFormat = "{2}", String titleFormat = "Click to open \"{3}\".", int maxWidth = TableDataConsts.ImgMaxWidth, int maxHeight = TableDataConsts.ImgMaxHeight, String relativeUrlPrefix = null, int rounding = 0, int border = 0)
            : base(TableDataFormats.Img, Options(imgUrlFormat, urlFormat, titleFormat, maxWidth, maxHeight, relativeUrlPrefix, rounding, border))
        {
            Rounding = Math.Clamp(rounding, 0, 100);
            Border = Math.Clamp(border, 0, 8);
        }

        /// <summary>
        /// The format options; the rounding and the border only when one of them is set (the format of a plain image is unchanged).
        /// </summary>
        static Object[] Options(String imgUrlFormat, String urlFormat, String titleFormat, int maxWidth, int maxHeight, String relativeUrlPrefix, int rounding, int border)
        {
            rounding = Math.Clamp(rounding, 0, 100);
            border = Math.Clamp(border, 0, 8);
            var o = new Object[] { imgUrlFormat ?? "{0}", urlFormat ?? "{2}", titleFormat ?? "Click to open \"{3}\".", maxWidth, maxHeight, relativeUrlPrefix };
            return (rounding == 0) && (border == 0) ? o : [.. o, rounding, border];
        }

        /// <summary>
        /// The rounding of the image corners in percent [0, 100]: 0 is square, 100 is round (the border-radius is Rounding * 0.5%).
        /// </summary>
        public int Rounding { get; }

        /// <summary>
        /// The width of the border around the image in px [0, 8], 0 for none.
        /// </summary>
        public int Border { get; }
    }

    /// <summary>
    /// Format values (user id's) as a clickable user icon, the image is fetched from "auth/UserImages/{id}/{size}".
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataUserIconAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// A clickable user icon.
        /// </summary>
        /// <param name="root">Path used to get back to site root</param>
        /// <param name="imageSize">The image size to display, ex: "small" (null is the same as "small")</param>
        /// <param name="urlFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The image url (after formatting). 
        /// The target for the link can (optionally) be controlled by prefixing (the evaluated) url with:
        /// '+' open in a new tab: "_blank" (default).
        /// '*' open in same frame: "_self".
        /// '^' open in same window: "_top".
        /// '-' open in parent frame: "_parent".
        /// </param>
        /// <param name="titleFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The image url (after formatting). 
        /// {3} = The url (after formatting). 
        /// </param>
        /// <param name="maxWidth">If greater than 0, set the max-width property</param>
        /// <param name="maxHeight">If greater than 0, set the max-height property</param>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], default 100: round, as the user picture of the app's user menu (see <see cref="TableDataImgAttribute.Rounding"/>)</param>
        /// <param name="border">The width of the border around the image in px [0, 8], default 1: as the user picture of the app's user menu (see <see cref="TableDataImgAttribute.Border"/>)</param>
        public TableDataUserIconAttribute(String root = "../", String imageSize = "small", String urlFormat = "{2}/../large", String titleFormat = "Click to open \"{3}\".", int maxWidth = TableDataConsts.ImgMaxWidth, int maxHeight = TableDataConsts.ImgMaxHeight, int rounding = 100, int border = 1)
            : base(String.Concat(root, "auth/UserImages/{0}/", imageSize ?? "small"), urlFormat, titleFormat, maxWidth, maxHeight, null, rounding, border)
        {
        }
    }



}



