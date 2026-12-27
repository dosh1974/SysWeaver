using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The connection parameters of a ComfyUI server (with ComfyUI-Connect).
    /// <see cref="ComfyUiParams"/> inherits these for the first server, <see cref="ComfyUiParams.AdditionalServers"/> has one for each other server.
    /// The (optional) ApiKey is sent as an "Authorization" header (use when ComfyUI is behind an authenticating proxy).
    /// </summary>
    public class ComfyUiServerParams : ApiKeyParams
    {
        /// <summary>
        /// The ComfyUI end point (base url), ex: "http://127.0.0.1:8188"
        /// </summary>
        [EditType(EditTypes.Url)]
        public String EndPoint = "http://127.0.0.1:8188";

        /// <summary>
        /// Optional name of the server, used in messages and the "ComfyUI servers" table.
        /// If null or empty the host and port of the end point is used, ex: "192.168.1.112:8188".
        /// </summary>
        public String ServerName;

        /// <summary>
        /// If false, the server isn't used (it's listed as disabled in the "ComfyUI servers" table).
        /// At least one server must be enabled.
        /// </summary>
        public bool Enabled = true;

        /// <summary>
        /// The authorization scheme used when an api key is supplied.
        /// An api key of the form "user:password" (or "user:hash") is sent as basic auth (base64 encoded for you) when this is "Bearer" or "Basic".
        /// </summary>
        public String AuthScheme = "Bearer";

        /// <summary>
        /// Optional ComfyUI token, sent as "_token" in the payload.
        /// ComfyUI-Connect uses this token when talking to ComfyUI (needed if ComfyUI requires a token, ex: comfyui-login).
        /// </summary>
        [EditPassword]
        public String ComfyUiToken;

        /// <summary>
        /// The network time out in seconds (a workflow request doesn't return until the workflow has completed, so this is the longest time a workflow may run, including the time it waits in the ComfyUI queue).
        /// Default 12 hours (heavy workloads, ex: long videos).
        /// </summary>
        public int NetworkTimeoutSeconds = 12 * 60 * 60;

        /// <summary>
        /// Number formats of model weights that this server doesn't run natively, ex: [ "NVFP4" ]: a workflow with such a model goes to another server if one is online.
        /// Null = from the GPU of the server (NVFP4 and FP4 unless it's an NVIDIA Blackwell GPU, ex: GeForce RTX 50), an empty array = none.
        /// </summary>
        public String[] AvoidWeights;

        /// <summary>
        /// If true, a workflow waits for all other heavy jobs on this machine (ComfyUI workflows and Blender operations of any SysWeaver process, see <see cref="HeavyJobGate"/>):
        /// only one runs at a time. Has no effect when the end point is on another machine.
        /// </summary>
        public bool OneHeavyJob = true;
    }

}
