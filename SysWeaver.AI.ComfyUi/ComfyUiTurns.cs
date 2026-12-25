using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// The order of waiting workflows: those that use the models that were used last go first, since loading other models takes far longer than most workflows
    /// (minutes, when they are on a network drive). Nobody is passed by for longer than a time
    /// </summary>
    public sealed partial class ComfyUiTurns
    {
        /// <param name="patience">The longest time a waiting workflow is passed by those of the loaded models, default 10 minutes</param>
        /// <param name="linger">How long the next workflow of the loaded models is waited for before other models are loaded (one that makes a series asks for the next when it has the last), default one second</param>
        public ComfyUiTurns(TimeSpan? patience = null, TimeSpan? linger = null)
        {
            Patience = patience ?? TimeSpan.FromMinutes(10);
            Linger = linger ?? TimeSpan.FromSeconds(1);
        }

        readonly TimeSpan Patience;
        readonly TimeSpan Linger;

        sealed class Waiter
        {
            public String Models;
            public long Since;
            public readonly TaskCompletionSource Go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        readonly Lock Sync = new();
        readonly List<Waiter> Waiting = [];
        /// <summary>
        /// The models that were used, the last first
        /// </summary>
        readonly List<String> Used = [];
        bool Busy;
        /// <summary>
        /// Not 0: nobody runs, the next one of the loaded models is waited for (each wait has a number of its own)
        /// </summary>
        long Lingering;
        long Lingers;

        [GeneratedRegex("\"([^\"\\r\\n]+\\.(?:safetensors|gguf|sft|ckpt|pth|pt|onnx))\"", RegexOptions.IgnoreCase)]
        private static partial Regex ModelRegex();

        /// <summary>
        /// The model files that a workflow names
        /// </summary>
        /// <param name="json">The workflow</param>
        /// <returns>A text that is the same for workflows with the same models</returns>
        public static String ModelsOf(String json) => String.Join('|', ModelRegex().Matches(json ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));

        /// <summary>
        /// Wait for the turn
        /// </summary>
        /// <param name="models">The models that are needed (<see cref="ModelsOf"/>)</param>
        /// <param name="cancel">Stops the waiting</param>
        /// <returns>To dispose when the workflow is done</returns>
        public async Task<IDisposable> Enter(String models, CancellationToken cancel = default)
        {
            cancel.ThrowIfCancellationRequested();
            var w = new Waiter { Models = models ?? "", Since = Environment.TickCount64 };
            lock (Sync)
            {
                Waiting.Add(w);
                if (!Busy)
                    Next(true);
                else if (Lingering != 0)
                    Next(false);
            }
            using (cancel.Register(() =>
            {
                lock (Sync)
                    if (Waiting.Remove(w))
                        w.Go.TrySetCanceled(cancel);
            }))
                await w.Go.Task.ConfigureAwait(false);
            return new Turn(this);
        }

        sealed class Turn(ComfyUiTurns owner) : IDisposable
        {
            ComfyUiTurns Owner = owner;
            public void Dispose() => Interlocked.Exchange(ref Owner, null)?.Done();
        }

        void Done()
        {
            long linger;
            lock (Sync)
            {
                if (Next(false))
                    return;
                if (Waiting.Count == 0)
                {
                    Busy = false;
                    return;
                }
                linger = Lingering = ++Lingers;
            }
            //  Only others wait: the one that was served last may ask for its next picture right away
            _ = Task.Delay(Linger).ContinueWith(_ =>
            {
                lock (Sync)
                    if (Lingering == linger && !Next(true))
                    {
                        Lingering = 0;
                        Busy = false;
                    }
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Let the next one go (inside the lock)
        /// </summary>
        /// <param name="any">False: only one that needs the models used last, or one that has waited too long</param>
        /// <returns>False if nobody goes</returns>
        bool Next(bool any)
        {
            if (Waiting.Count == 0)
                return false;
            //  (in the order of arrival)
            var first = Waiting[0];
            var late = Environment.TickCount64 - first.Since >= Patience.TotalMilliseconds;
            var w = late ? first : Waiting.Where(x => Used.Contains(x.Models)).MinBy(x => Used.IndexOf(x.Models));
            w ??= first;
            if (!any && !late && w.Models != Used[0])
                return false;
            Waiting.Remove(w);
            Used.Remove(w.Models);
            Used.Insert(0, w.Models);
            if (Used.Count > 8)
                Used.RemoveAt(8);
            Busy = true;
            Lingering = 0;
            w.Go.TrySetResult();
            return true;
        }
    }
}
