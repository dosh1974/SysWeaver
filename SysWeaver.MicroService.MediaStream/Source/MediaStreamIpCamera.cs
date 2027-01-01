using System;
using System.Threading;
using SysWeaver.MicroService.MediaStreamSource;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A network / security camera, only the <see cref="Host"/> is required: the camera is asked for the addresses of its streams (using ONVIF, that most cameras have).
    /// For a camera without ONVIF: set the <see cref="Path"/>.
    /// </summary>
    public sealed class MediaStreamIpCamera : MediaStreamFfmpegParams
    {
        /// <summary>
        /// The name or address of the camera, ex: "192.168.1.20"
        /// </summary>
        public String Host;

        /// <summary>
        /// The user and password, null if the camera doesn't need any
        /// </summary>
        public CredentialParams Credentials;

        /// <summary>
        /// The stream of the camera to use: 0 = the one with the largest picture, 1 = the next (most cameras have a small one for overviews) ...
        /// </summary>
        public int Stream;

        /// <summary>
        /// The path of the rtsp stream, ex: "/h264/ch1/main". Null = ask the camera (and use <see cref="Stream"/>).
        /// </summary>
        public String Path;

        /// <summary>
        /// The rtsp port, 0 = what the camera says (554 when there is a <see cref="Path"/>)
        /// </summary>
        public int Port;

        /// <summary>
        /// The ONVIF port, 0 = try the usual ones
        /// </summary>
        public int OnvifPort;

        /// <summary>
        /// Use udp for the media: less delay on a bad network, but lost packets are seen
        /// </summary>
        public bool Udp;

        //  What the camera answered
        volatile String Found;

        /// <inheritdoc/>
        protected internal override void Validate()
        {
            if (Uri.CheckHostName(Host?.Trim().Trim('[', ']')) == UriHostNameType.Unknown)
                throw new ArgumentException("The " + nameof(Host) + " of the camera must be a host name or an address");
        }

        /// <inheritdoc/>
        protected internal override MediaStreamInput GetInput(bool failed, CancellationToken cancel)
        {
            String user = null;
            String password = null;
            Credentials?.GetUserPassword(out user, out password, false);
            var host = Host.Trim().Trim('[', ']');
            if (host.Contains(':'))
                host = "[" + host + "]";
            var port = Port > 0 ? Port : 554;
            var path = Path;
            if (String.IsNullOrEmpty(path))
            {
                var found = failed ? null : Found;
                if (found == null)
                {
                    //  Always the configured host: the password isn't sent to another one because a camera says so (and it may know itself by another address)
                    var uri = Onvif.GetStreamUri(host, OnvifPort, user, password, Stream, TimeSpan.FromSeconds(Math.Max(1, TimeoutSeconds)), cancel);
                    if (Port <= 0)
                        port = uri.Port > 0 ? uri.Port : port;
                    found = port + uri.PathAndQuery;
                    Found = found;
                }
                path = found;
            }
            else
                path = port + (path.StartsWith('/') ? path : "/" + path);
            var login = String.IsNullOrEmpty(user) ? "" : Uri.EscapeDataString(user) + ":" + Uri.EscapeDataString(password ?? "") + "@";
            return new MediaStreamInput
            {
                Url = "rtsp://" + login + host + ":" + path,
                Options = Udp ? UdpOptions : null,
            };
        }

        static readonly System.Collections.Generic.Dictionary<String, String> UdpOptions = new(StringComparer.Ordinal)
        {
            { "rtsp_transport", "udp" },
            //  (the packets may arrive in another order)
            { "max_delay", "100000" },
        };
    }
}
