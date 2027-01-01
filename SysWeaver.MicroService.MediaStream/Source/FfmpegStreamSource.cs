using System;
using System.Threading;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Runs a <see cref="FfmpegSession"/>
    /// </summary>
    sealed class FfmpegStreamSource : MediaStreamThreadSource
    {
        public FfmpegStreamSource(MediaStream stream, MediaStreamFfmpegParams p, IMessageHost msg) : base(stream, msg, p.MaxRetrySeconds)
        {
            p.Validate();
            Params = p;
        }

        readonly MediaStreamFfmpegParams Params;
        readonly Mp4Writer.TimeLine Time = new Mp4Writer.TimeLine();

        protected override bool Connect(bool failed, Action<String> onConnected, Action onLive, CancellationToken cancel)
        {
            var p = Params;
            using var session = new FfmpegSession(p, p.GetInput(failed, cancel), Stream, Time, cancel);
            session.Open();
            onConnected(session.Info);
            return session.Run(onLive);
        }
    }
}
