using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SysWeaver.AI
{
    /// <summary>
    /// An extra part of a chat's or an agent's system prompt that steers it to one kind of result (ex: a sound designer to "the sound of a symbol
    /// win": its length, its excitement, what it follows). A chat has one at a time (<see cref="AiChatSessionBase.Enhancer"/>), an agent gets the one
    /// that the CreateAgent call names (<see cref="AiAgentOptions.Enhancer"/>) of those its template lists (<see cref="AiAgentTemplate.Enhancers"/>).
    /// </summary>
    public sealed class AiPromptEnhancer
    {
        /// <inheritdoc />
        public override string ToString() => Id;

        /// <summary>
        /// The id, unique among the enhancers of a chat or a template, ex: "SymbolWin" (letters and digits, case is ignored)
        /// </summary>
        public String Id;

        /// <summary>
        /// The name to show, ex: "Symbol win sound"
        /// </summary>
        public String Name;

        /// <summary>
        /// One line on what it is for, for the user or the model that chooses one
        /// </summary>
        public String Description;

        /// <summary>
        /// The name of an icon of the user interface, null for none
        /// </summary>
        public String Icon;

        /// <summary>
        /// The order in a list (lowest first, then by name)
        /// </summary>
        public int Order;

        /// <summary>
        /// The instructions (markdown): what is made, its limits, its character, what to follow
        /// </summary>
        public String Instructions;

        /// <summary>
        /// What a reviewer of the results must check (one or two sentences, added to the goal of a review: <see cref="ReviewGoal"/>), null for none
        /// </summary>
        public String Review;

        /// <summary>
        /// The app's own settings of the enhancer (the header lines of <see cref="Parse"/> that aren't fields of this class), never null, case is ignored
        /// </summary>
        public IReadOnlyDictionary<String, String> Settings = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The part of the system prompt: what an enhancer is worth against the rest of the prompt and against the request, then its instructions
        /// </summary>
        /// <returns>The text, minimized (<see cref="AiTools.MinimizePrompt(string)"/>)</returns>
        public String ToPrompt()
            => Prompt ??= AiTools.MinimizePrompt(String.Concat(
                "# Assignment: ", Name, "\n\n",
                "Everything you make here is of this kind. Where the assignment differs from the general advice above, the assignment wins; where the request itself ",
                "asks for something else (a length, a mood, a size), the request wins.\n\n",
                Instructions?.Trim()));

        String Prompt;

        /// <summary>
        /// The goal of a review with what the enhancer wants checked added to it
        /// </summary>
        /// <param name="enhancer">The enhancer of the chat whose result is reviewed, null for none</param>
        /// <param name="goal">The goal the model gave, may be null</param>
        /// <returns>The goal, unchanged when there is no enhancer</returns>
        public static String ReviewGoal(AiPromptEnhancer enhancer, String goal)
        {
            if (enhancer == null)
                return goal;
            var kind = String.IsNullOrWhiteSpace(enhancer.Review) ? enhancer.Name + "." : String.Concat(enhancer.Name, ". ", enhancer.Review.Trim());
            return String.IsNullOrWhiteSpace(goal) ? kind : String.Concat(goal.Trim(), "\nIts kind: ", kind);
        }

        /// <summary>
        /// Find an enhancer by its id or its name (case is ignored)
        /// </summary>
        /// <param name="list">The enhancers, may be null</param>
        /// <param name="id">The id or name, null or empty for none</param>
        /// <returns>The enhancer, null when no id is given</returns>
        /// <exception cref="ArgumentException">There is no such enhancer (the message lists the ids)</exception>
        public static AiPromptEnhancer Find(IEnumerable<AiPromptEnhancer> list, String id)
        {
            id = id?.Trim();
            if (String.IsNullOrEmpty(id))
                return null;
            var all = (list ?? []).Where(x => x != null).ToList();
            return all.FirstOrDefault(x => id.Equals(x.Id, StringComparison.OrdinalIgnoreCase))
                ?? all.FirstOrDefault(x => id.Equals(x.Name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("There is no enhancer " + id.ToQuoted() + (all.Count > 0 ? ", use one of: " + String.Join(", ", all.Select(x => x.Id)) : ": this has none"));
        }

        /// <summary>
        /// Find one enhancer, or several by their ids with commas between ("ReelSpin, ReelStop"): together they are one, for an agent that makes one result of each kind in the same work
        /// </summary>
        /// <param name="list">The enhancers, may be null</param>
        /// <param name="ids">The id or name, or the ids, null or empty for none</param>
        /// <returns>The enhancer, null when no id is given. Of several the settings that all have in common</returns>
        /// <exception cref="ArgumentException">There is no such enhancer (the message lists the ids)</exception>
        public static AiPromptEnhancer FindAll(IEnumerable<AiPromptEnhancer> list, String ids)
        {
            var parts = (ids ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var all = (list ?? []).ToList();
            if ((parts.Length < 2) || all.Any(x => ids.Trim().Equals(x?.Name, StringComparison.OrdinalIgnoreCase)))
                return Find(all, ids);
            var found = parts.Select(x => Find(all, x)).Distinct().ToList();
            if (found.Count == 1)
                return found[0];
            return new AiPromptEnhancer
            {
                Id = String.Join(", ", found.Select(x => x.Id)),
                Name = String.Join(", ", found.Select(x => x.Name)),
                Description = "Results of several kinds",
                Icon = found[0].Icon,
                Order = found[0].Order,
                Review = String.Join("\n", found.Where(x => !String.IsNullOrWhiteSpace(x.Review)).Select(x => String.Concat("(", x.Id, ") ", x.Review.Trim()))),
                Instructions = String.Concat("You make results of several kinds, each by the rules of its own kind:\n\n", String.Join("\n\n", found.Select(x => String.Concat("# ", x.Id, "\n\n", x.Instructions.Trim())))),
                Settings = found[0].Settings.Where(x => found.All(y => y.Settings.TryGetValue(x.Key, out var v) && (v == x.Value))).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase),
            };
        }

        /// <summary>
        /// Read an enhancer from a text file: header lines ("Name: Symbol win sound", "Description: ...", "Icon: star", "Order: 10", "Review: ...", and any
        /// setting of the app), an empty line, then the instructions as markdown
        /// </summary>
        /// <param name="id">The id (the file's name without its ending)</param>
        /// <param name="text">The text</param>
        /// <returns>The enhancer</returns>
        /// <exception cref="FormatException">A header line is invalid, or the name, the description or the instructions are missing</exception>
        public static AiPromptEnhancer Parse(String id, String text)
        {
            var lines = (text ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n").Split('\n');
            var head = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            int i = 0;
            for (; i < lines.Length && !String.IsNullOrWhiteSpace(lines[i]); ++i)
            {
                var colon = lines[i].IndexOf(':');
                if (colon <= 0)
                    throw new FormatException("The enhancer " + id.ToQuoted() + " has an invalid header line (Key: value): " + lines[i].ToQuoted());
                if (!head.TryAdd(lines[i].Substring(0, colon).Trim(), lines[i].Substring(colon + 1).Trim()))
                    throw new FormatException("The enhancer " + id.ToQuoted() + " has the header " + lines[i].Substring(0, colon).Trim().ToQuoted() + " twice");
            }
            String take(String key, bool needed)
            {
                if (head.Remove(key, out var v) && v.Length > 0)
                    return v;
                return needed ? throw new FormatException("The enhancer " + id.ToQuoted() + " has no " + key) : null;
            }
            var res = new AiPromptEnhancer
            {
                Id = id,
                Name = take(nameof(Name), true),
                Description = take(nameof(Description), true),
                Icon = take(nameof(Icon), false),
                Review = take(nameof(Review), false),
                Instructions = String.Join('\n', lines.Skip(i)).Trim(),
            };
            var order = take(nameof(Order), false);
            if (order != null && !int.TryParse(order, NumberStyles.Integer, CultureInfo.InvariantCulture, out res.Order))
                throw new FormatException("The enhancer " + id.ToQuoted() + " has an invalid Order: " + order.ToQuoted());
            if (res.Instructions.Length <= 0)
                throw new FormatException("The enhancer " + id.ToQuoted() + " has no instructions");
            res.Settings = head;
            return res;
        }
    }

    /// <summary>
    /// A prompt enhancer of an agent as the ListAgentTemplates tool returns it
    /// </summary>
    public class AiPromptEnhancerInfo
    {
        /// <inheritdoc />
        public override string ToString() => Id;

        /// <summary>
        /// The id, the value to use as the Enhancer when creating an agent
        /// </summary>
        public String Id;

        /// <summary>
        /// What it makes the agent do
        /// </summary>
        public String Description;
    }
}
