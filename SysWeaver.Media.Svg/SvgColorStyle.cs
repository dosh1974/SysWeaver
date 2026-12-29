using System;
using System.Text;

namespace SysWeaver.Media
{
    /// <summary>
    /// A fill and stroke style (css)
    /// </summary>
    public class SvgColorStyle : ISvgCss
    {
        /// <summary>
        /// The fill color (any css color or "url(#id)"), null or empty for no fill ("none")
        /// </summary>
        public String FillColor = "#0ff";
        /// <summary>
        /// The stroke color, null to use the <see cref="FillColor"/>
        /// </summary>
        public String StrokeColor;
        /// <summary>
        /// The stroke width (in px), zero or less for no stroke
        /// </summary>
        public double StrokeWidth;
        /// <summary>
        /// The stroke line join, null or empty to not set it
        /// </summary>
        public String LineJoin = "round";

        /// <summary>
        /// Get the css declarations (one per line, indented with three tabs): fill, and if the stroke width is greater than zero and there is a stroke color:
        /// stroke, stroke-linejoin and stroke-width.
        /// If there is no stroke width and the stroke color is "none", "stroke-width: 0px" is added.
        /// </summary>
        /// <returns>The css declarations</returns>
        public String GetCss()
        {
            //  Built in a pooled buffer (only the css text is allocated)
            var nl = Environment.NewLine;
            var b = new SvgTextBuilder(160);
            b.Append("\t\t\tfill: ");
            b.Append(String.IsNullOrEmpty(FillColor) ? "none" : FillColor);
            b.Append(';');
            b.Append(nl);
            if (StrokeWidth > 0)
            {
                var col = StrokeColor ?? FillColor;
                if (!String.IsNullOrEmpty(col))
                {
                    b.Append("\t\t\tstroke: ");
                    b.Append(col);
                    b.Append(';');
                    b.Append(nl);
                    if (!String.IsNullOrEmpty(LineJoin))
                    {
                        b.Append("\t\t\tstroke-linejoin: ");
                        b.Append(LineJoin);
                        b.Append(';');
                        b.Append(nl);
                    }
                    b.Append("\t\t\tstroke-width: ");
                    b.Append(StrokeWidth, SvgTools.FullDecimals);
                    b.Append("px;");
                    b.Append(nl);
                }
            }else
            {
                if (StrokeColor == "none")
                {
                    b.Append("\t\t\tstroke-width: 0px;");
                    b.Append(nl);
                }
            }
            return b.ToStringAndDispose();
        }

        /// <summary>
        /// The css declarations in a block (without a selector)
        /// </summary>
        /// <returns>The css block</returns>
        public override string ToString() => String.Concat("\t\t{\n", GetCss(), "\t\t}");

    }


}