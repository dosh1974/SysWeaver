using System;

namespace SysWeaver.BrowserRelay
{
    /// <summary>
    /// A page asks for work (<see cref="BrowserRelayService.Work"/>)
    /// </summary>
    public sealed class BrowserRelayWorkRequest
    {
        /// <summary>
        /// The page's id (random, made by the page when it starts relaying)
        /// </summary>
        public String Page;
        /// <summary>
        /// How long to wait for work (ms, at most 25000)
        /// </summary>
        public int WaitMs;
        /// <summary>
        /// The requests the page is still working on (a request the page got but no longer has fails)
        /// </summary>
        public String[] Active;
    }

    /// <summary>
    /// A request for a page to make (fetch)
    /// </summary>
    public sealed class BrowserRelayRequest
    {
        /// <summary>
        /// The request's id
        /// </summary>
        public String Id;
        /// <summary>
        /// The http method, ex: "POST"
        /// </summary>
        public String Method;
        /// <summary>
        /// The absolute url to fetch
        /// </summary>
        public String Url;
        /// <summary>
        /// The headers to send, as alternating names and values
        /// </summary>
        public String[] Headers;
        /// <summary>
        /// The body (null if none)
        /// </summary>
        public Byte[] Body;
    }

    /// <summary>
    /// The work of a page (<see cref="BrowserRelayService.Work"/>)
    /// </summary>
    public sealed class BrowserRelayWork
    {
        /// <summary>
        /// The requests to make (null if none)
        /// </summary>
        public BrowserRelayRequest[] Requests;
        /// <summary>
        /// Requests of this page that were cancelled (abort them), null if none
        /// </summary>
        public String[] Cancel;
    }

    /// <summary>
    /// A part of a response (<see cref="BrowserRelayService.Respond"/>): the first part (Seq 0) has the status and the headers, the last one
    /// has End (or an Error).
    /// </summary>
    public sealed class BrowserRelayResponse
    {
        /// <summary>
        /// The request's id
        /// </summary>
        public String Id;
        /// <summary>
        /// The page's id
        /// </summary>
        public String Page;
        /// <summary>
        /// The part's number (0, 1, 2 ...)
        /// </summary>
        public int Seq;
        /// <summary>
        /// The http status (first part only)
        /// </summary>
        public int Status;
        /// <summary>
        /// The response headers the page can see, as alternating names and values (first part only)
        /// </summary>
        public String[] Headers;
        /// <summary>
        /// The next bytes of the body (null if none)
        /// </summary>
        public Byte[] Data;
        /// <summary>
        /// The body is complete
        /// </summary>
        public bool End;
        /// <summary>
        /// The request failed (the fetch failed, the page doesn't allow the url ...), ends the response
        /// </summary>
        public String Error;
    }

    /// <summary>
    /// The answer to a part of a response
    /// </summary>
    public sealed class BrowserRelayResponseResult
    {
        /// <summary>
        /// The response isn't wanted anymore (cancelled, or the reader is gone): stop the fetch
        /// </summary>
        public bool Stop;
    }
}
