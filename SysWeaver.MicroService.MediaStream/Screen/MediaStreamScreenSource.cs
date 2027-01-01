using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using SysWeaver.Media;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Captures a screen: decides when to capture, everything that isn't specific to an operating system.
    /// A picture is only captured and encoded when something changed, then it's sent at once.
    /// </summary>
    sealed class MediaStreamScreenSource : MediaStreamThreadSource
    {
        public MediaStreamScreenSource(MediaStream stream, MediaStreamScreen p, IMessageHost msg, IMediaStreamScreens platform = null) : base(stream, msg, p.MaxRetrySeconds)
        {
            if ((p.MaxWidth < 0) || (p.MaxHeight < 0))
                throw new ArgumentException("The size of the media stream " + stream.Name.ToQuoted() + " can't be negative");
            Params = p;
            Msg = msg;
            Platform = platform;
        }

        readonly MediaStreamScreen Params;
        readonly IMessageHost Msg;
        readonly IMediaStreamScreens Platform;
        readonly Mp4Writer.TimeLine Time = new Mp4Writer.TimeLine();

        /// <summary>
        /// A still picture is sent this often, so that new viewers get something and the others know that the stream is alive
        /// </summary>
        const double RepeatMs = 1000;

        /// <summary>
        /// The screen can be away for a moment when it changes (another resolution, a full screen program), viewers only notice when it takes longer
        /// </summary>
        const double AwayMs = 2000;

        //  Server time - the time line of the stream, in ms
        double Offset = double.NaN;
        //  The graphics card didn't work: don't try it every time
        bool CpuOnly;

        protected override bool Connect(bool failed, Action<String> onConnected, Action onLive, CancellationToken cancel)
        {
            RuntimeHelpers.RunClassConstructor(typeof(Ffmpeg).TypeHandle);
            var screens = Platform ?? MediaStreamScreen.GetPlatform();
            var away = double.NaN;
            for (; ; )
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    var writer = new Mp4Writer(Stream, Time);
                    using var capture = Open(screens, writer, out var encoder);
                    using (encoder)
                    {
                        onConnected(String.Concat("screen ", capture.Info, " > ", encoder.Name, " ", capture.Width, "x", capture.Height));
                        Run(capture, encoder, onLive, cancel);
                    }
                    away = MediaStream.Now;
                }
                catch (MediaStreamSourceException) when ((MediaStream.Now - away) < AwayMs)
                {
                    if (cancel.WaitHandle.WaitOne(100))
                        cancel.ThrowIfCancellationRequested();
                }
            }
        }

        MediaStreamScreenCapture Open(IMediaStreamScreens screens, Mp4Writer writer, out MediaStreamScreenEncoder encoder)
        {
            var p = Params;
            var mode = p.Encoder;
            var problems = new List<String>();
            if ((mode != MediaStreamScreenEncoders.Cpu) && !CpuOnly)
            {
                MediaStreamScreenCapture c = null;
                try
                {
                    c = screens.Open(p, true);
                    encoder = MediaStreamScreenEncoder.Open(c, p, writer, problems);
                    if (encoder != null)
                        return c;
                }
                catch (NotSupportedException ex)
                {
                    problems.Add(ex.Message);
                }
                catch
                {
                    c?.Dispose();
                    throw;
                }
                c?.Dispose();
                var why = "The graphics card can't encode the screen (" + String.Join(", ", problems) + ")";
                if (mode == MediaStreamScreenEncoders.Gpu)
                    throw new MediaStreamSourceException(why);
                CpuOnly = true;
                Msg?.AddMessage("[MediaStream] " + Stream.Name.ToQuoted() + ": " + why + ", copying the pictures instead", MessageLevels.Warning);
                problems.Clear();
            }
            var cpu = screens.Open(p, false);
            try
            {
                encoder = MediaStreamScreenEncoder.Open(cpu, p, writer, problems);
                if (encoder == null)
                    throw new MediaStreamSourceException("The screen can't be encoded (" + String.Join(", ", problems) + ")");
                return cpu;
            }
            catch
            {
                cpu.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Capture until the screen is lost or the source is stopped
        /// </summary>
        unsafe void Run(MediaStreamScreenCapture capture, MediaStreamScreenEncoder encoder, Action onLive, CancellationToken cancel)
        {
            var interval = 1000.0 / Math.Clamp(Params.FrameRate, 1, 240);
            var live = false;
            double due = 0;
            var sent = double.NaN;
            void Live(bool pushed)
            {
                if (!pushed || live)
                    return;
                live = true;
                onLive();
            }
            for (; ; )
            {
                cancel.ThrowIfCancellationRequested();
                var now = MediaStream.Now;
                while (due > now)
                {
                    //  (some encoders need a moment)
                    var behind = encoder.IsBehind;
                    capture.Sleep(behind ? Math.Min(2, due - now) : due - now);
                    if (behind)
                        Live(encoder.Poll());
                    now = MediaStream.Now;
                }
                //  Again when nothing changes: seldom, but soon if the encoder still has the last picture
                var again = Double.IsNaN(sent) ? double.MaxValue : sent + (encoder.IsBehind ? interval : RepeatMs);
                var change = capture.Wait((int)Math.Ceiling(Math.Clamp(again - now, 0, 200)));
                if (change == MediaStreamScreenChanges.Lost)
                    return;
                now = MediaStream.Now;
                if (change == MediaStreamScreenChanges.Changed)
                    capture.Render(encoder.NewFrame());
                else if (now < again)
                    continue;
                if (Double.IsNaN(sent))
                {
                    //  The time line goes on, but the time that the source was stopped isn't in it
                    var end = Time.VideoEnd;
                    if (Double.IsNaN(Offset) || (((now - Offset) / 1000) > end))
                        Offset = now - end * 1000;
                }
                sent = now;
                Live(encoder.Encode((now - Offset) / 1000, change == MediaStreamScreenChanges.Changed));
                //  (on time, but never two at once to catch up)
                due = Math.Max(due + interval, now + interval * 0.5);
            }
        }
    }
}
