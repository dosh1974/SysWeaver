using System;
using System.Collections.Generic;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Parameters of the <see cref="MediaStreamService"/>
    /// </summary>
    public sealed class MediaStreamParams
    {
        /// <summary>
        /// The streams to serve (more can be added at run time using <see cref="MediaStreamService.AddStream"/>)
        /// </summary>
        public MediaStreamConfig[] Streams;

        /// <summary>
        /// The maximum number of simultaneous viewers of all streams (a viewer keeps a connection open), more get a 503
        /// </summary>
        public int MaxViewers = 1000;

        /// <summary>
        /// A response is ended (and the player continues with a new request, without an interruption) after this many seconds.
        /// Limits how long a viewer that is gone is counted (and keeps a source running): the http servers don't tell when a connection is closed.
        /// The player says when it leaves, so this is only for lost connections.
        /// </summary>
        public int MaxResponseSeconds = 30;
    }

    /// <summary>
    /// How the video or audio of a source is sent to the viewers
    /// </summary>
    public enum MediaStreamCodecModes
    {
        /// <summary>
        /// Send the data as is when browsers can play the codec (no quality loss, no added latency and almost no cpu), else encode it (to H.264 / AAC)
        /// </summary>
        Auto = 0,
        /// <summary>
        /// Always encode (to H.264 / AAC), ex: a HEVC camera for browsers without HEVC support, or to get more frequent key frames
        /// </summary>
        Encode,
        /// <summary>
        /// Never encode, it's an error if browsers can't play the codec (audio is dropped)
        /// </summary>
        Copy,
        /// <summary>
        /// Leave it out (audio only: a stream always has a video)
        /// </summary>
        None,
    }

    /// <summary>
    /// The definition of a stream
    /// </summary>
    public sealed class MediaStreamConfig
    {
        /// <summary>
        /// The id of the stream (a guid), the stream is served at "streams/[Id]".
        /// </summary>
        public String Id;

        /// <summary>
        /// The display name
        /// </summary>
        public String Name;

        /// <summary>
        /// The security tokens required to view the stream (comma separated, any of them is enough).
        /// Empty (the default) = any signed in user, null = public.
        /// </summary>
        public String Auth = "";

        /// <summary>
        /// The source to read, one of <see cref="MediaStreamUrl"/>, <see cref="MediaStreamIpCamera"/>, <see cref="MediaStreamWebCamera"/>, <see cref="MediaStreamTestPattern"/>, <see cref="MediaStreamScreen"/>
        /// or a type of your own. In a configuration "Type" selects it: { "Type": "IpCamera", "Host": "192.168.1.20" }, see <see cref="MediaStreamSourceConverter"/>.
        /// Null for a stream that code pushes data to (see <see cref="MediaStream.Push"/>)
        /// </summary>
        public MediaStreamSourceParams Source;

        /// <summary>
        /// The number of seconds of media to keep on the server (what a client can resume from after a network problem).
        /// The data from the latest key frame is always kept (within <see cref="BufferMb"/>), so new viewers can start at once.
        /// </summary>
        public double BufferSeconds = 15;

        /// <summary>
        /// The maximum size of the buffer in MB
        /// </summary>
        public int BufferMb = 64;

        /// <summary>
        /// A viewer that is this many seconds behind (a too slow connection) skips to the latest key frame instead of falling further behind
        /// </summary>
        public double MaxLagSeconds = 4;

        /// <summary>
        /// If true the source is always running, else (the default) it's started by the first viewer and stopped <see cref="IdleSeconds"/> after the last one left
        /// </summary>
        public bool AlwaysOn;

        /// <summary>
        /// The number of seconds that a source keeps running without viewers
        /// </summary>
        public int IdleSeconds = 30;
    }

}
