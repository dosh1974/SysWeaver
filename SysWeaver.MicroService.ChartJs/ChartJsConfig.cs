using System;
using SysWeaver.AI;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The configuration of a chart (a Chart.js configuration with some additions)
    /// </summary>
    public sealed class ChartJsConfig
    {
        /// <summary>
        /// The type of chart to generate
        /// Types are:
        /// "bar"
        /// "line"
        /// "pie"
        /// "doughnut"
        /// "polarArea"
        /// </summary>
        [AiOptional]
        public string type = "bar";

        /// <summary>
        /// The data of the chart
        /// </summary>
        public ChartJsData data;

        /// <summary>
        /// Options for displaying the data
        /// </summary>
        [AiOptional]
        public ChartJsOptions options;

        /// <summary>
        /// The refresh rate in ms of this chart
        /// </summary>
        [AiIgnore]
        public int RefreshRate;

        /// <summary>
        /// What chart types this can be interchanged with.
        /// null means all chart types (default)
        /// Empty array means no chart types.
        /// Types are:
        /// "bar"
        /// "barv"
        /// "barh"
        /// "line"
        /// "linev"
        /// "lineh"
        /// "pie"
        /// "doughnut"
        /// "polararea"
        /// </summary>
        [AiIgnore]
        public string[] ValidTypes;


        /// <summary>
        /// Number of decimals to use
        /// </summary>
        [AiOptional]
        public int Precision = -2;


        /// <summary>
        /// The title of this chart, used as filename etc.
        /// Max length is 64.
        /// </summary>
        [AiOptional]
        [AutoTranslate]
        [AutoTranslateContext("This is the title of chart image, it will also be used when saving the chart as a file, do NOT user any invalid chars")]
        public String Title;


        /// <summary>
        /// The prefix string for a value label
        /// </summary>
        [AiOptional]
        public String ValuePrefix = "";

        /// <summary>
        /// The suffix string for a value label
        /// </summary>
        [AiOptional]
        public String ValueSuffix = "";

        /// <summary>
        /// Value label control:
        /// 0 = Formatted Value with prefix and suffix.
        /// 1 = Label and Value.
        /// 2 = Label.
        /// 3 = First line of the label.
        /// 4 = None
        /// 5 = Raw value 
        /// 6 = Formatted value
        /// </summary>
        [AiOptional]
        public int ValueLabel;

        /// <summary>
        /// True if the chart has a design of its own (colors, line widths, points, bar shapes, grid, shadow): the chart page draws it as it is,
        /// instead of the theme's colors and look (the user can still pick another color scheme in the chart's menu)
        /// </summary>
        [AiOptional]
        public bool? KeepDesign;

        /// <summary>
        /// True to disable ability to order the data
        /// </summary>
        [AiIgnore]
        public bool? DisableOrderMenu;

        /// <summary>
        /// True to disable ability to colorize the data
        /// </summary>
        [AiIgnore]
        public bool? DisableColorMenu;

    }




}
