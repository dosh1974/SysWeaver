using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SysWeaver.Chat;

namespace SysWeaver.AI
{
    /// <summary>
    /// The tools that a model called in one round: the icons to show and the calls behind each icon (<see cref="ChatToolInfo"/>, updated while the tools run)
    /// </summary>
    public sealed class AiToolBatch
    {
        /// <summary>
        /// The max length of a tool description
        /// </summary>
        const int MaxDescription = 2000;

        /// <summary>
        /// The icons of the tools, the most used first, ex: "🧰x2-🎨"
        /// </summary>
        public readonly String Text;

        /// <summary>
        /// The icons in <see cref="Text"/>, in text order
        /// </summary>
        public readonly IReadOnlyList<ChatToolIcon> Icons;

        /// <inheritdoc />
        public override String ToString() => Text;

        /// <summary>
        /// Create a batch
        /// </summary>
        /// <param name="calls">The icon ("" for none) and the call of every known tool, in call order</param>
        internal AiToolBatch(IEnumerable<ValueTuple<String, ChatToolInfo>> calls)
        {
            var sb = new StringBuilder();
            var icons = new List<ChatToolIcon>();
            bool prevIsDigit = false;
            foreach (var x in calls.GroupBy(x => x.Item1, x => x.Item2, StringComparer.Ordinal).OrderByDescending(x => x.Count()))
            {
                if (sb.Length > 0)
                    sb.Append('-');
                if (prevIsDigit)
                    sb.Append(' ');
                var infos = x.ToArray();
                var pos = sb.Length;
                sb.Append(x.Key);
                prevIsDigit = (infos.Length > 1) || (x.Key.Length == 0);
                if (prevIsDigit)
                    sb.Append('x').Append(infos.Length);
                icons.Add(new ChatToolIcon
                {
                    Pos = pos,
                    Length = sb.Length - pos,
                    Calls = infos,
                });
            }
            Text = sb.ToString();
            Icons = icons;
        }

        /// <summary>
        /// Create the information about a call that hasn't started
        /// </summary>
        /// <param name="tool">The tool</param>
        /// <returns>The information, updated by the caller when the call starts and ends</returns>
        internal static ChatToolInfo CreateInfo(AiTool tool)
            => new ChatToolInfo
            {
                Name = tool.Name,
                //  (without the return type and the REST API url that the model gets)
                Description = tool.Desc?.Trim().LimitLength(MaxDescription),
            };

        /// <summary>
        /// Get the icons for a text that contains <see cref="Text"/>, the calls are shared (they are still updated)
        /// </summary>
        /// <param name="offset">Where <see cref="Text"/> starts in the text</param>
        /// <returns>The icons with the positions in that text</returns>
        public IEnumerable<ChatToolIcon> IconsAt(int offset)
            => Icons.Select(x => new ChatToolIcon
            {
                Pos = x.Pos + offset,
                Length = x.Length,
                Calls = x.Calls,
            });
    }
}
