using System;

namespace SysWeaver.Net
{


    /// <summary>
    /// Parameters for <see cref="NetHttpServer"/>.
    /// </summary>
    public class NetHttpServerParams : HttpServerBaseParams
    {
        /// <summary>
        /// The prefixes to listen on
        /// </summary>
        public HttpServerPrefix[] ListenOn = [
            HttpServerPrefix.DefaultExternalHttps
        ];



        /// <summary>
        /// If any of the specified prefixes fails, the server will still work
        /// </summary>
        public bool IgnoreBadPrefixes = true;

        /// <summary>
        /// When shutting down, wait for any pending request for these many seconds
        /// </summary>
        public int SecondsToWait = 30;

        /// <summary>
        /// Windows: ask for a 1 ms timer resolution (timeBeginPeriod) while the server listens. Under load, requests to a HttpListener wait for timer
        /// ticks inside the process (15.6 ms by default), far more often when a response has headers of its own (the security headers): measured
        /// 2026-11-28 with a separate client process, 64 connections, five headers: ~22 000 requests/s at the default resolution, ~112 000 at 1 ms
        /// (and ~220 000 to ~300 000 without headers). The cost is more timer interrupts (power) while the process runs; set false on battery
        /// powered or idle-heavy machines.
        /// </summary>
        public bool HighTimerResolution = true;


        /// <summary>
        /// Optional instance name of the translator (ITranslator) to use, null for the default instance
        /// </summary>
        public String TranslatorInstance;

        /// <summary>
        /// Optional instance name of the API audit service (IApiAuditService) to use, null for the default instance
        /// </summary>
        public String AuditInstance;


    }
}
