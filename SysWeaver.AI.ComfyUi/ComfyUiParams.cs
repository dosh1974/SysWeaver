using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters for the ComfyUI service (using the ComfyUI-Connect REST API).
    /// See: https://github.com/Good-Dream-Studio/ComfyUI-Connect
    /// The (optional) ApiKey is sent as an "Authorization" header (use when ComfyUI is behind an authenticating proxy).
    /// The connection parameters (inherited from <see cref="ComfyUiServerParams"/>) are those of the first server, more servers can be added using <see cref="AdditionalServers"/>.
    /// </summary>
    public class ComfyUiParams : ComfyUiServerParams
    {
        #region Servers

        /// <summary>
        /// Optional additional ComfyUI servers (each with ComfyUI-Connect), every server has its own connection parameters (EndPoint, ServerName, Enabled, ApiKey / CredFile, AuthScheme, ComfyUiToken, NetworkTimeoutSeconds and OneHeavyJob).
        /// The first server is the one of the connection parameters of these parameters.
        /// The workflows (folders, defaults etc) are the same on all servers (the models that the workflows use must be available on every server).
        /// A job runs on one server: a server that has the models of the workflow loaded (or is about to load them) is preferred, since loading other models takes long (minutes, when they are on a network drive).
        /// Otherwise an idle server is used, the one that was used the longest time ago (least recently used) loads the new models.
        /// </summary>
        public ComfyUiServerParams[] AdditionalServers;

        /// <summary>
        /// The number of seconds between the status checks of the servers (the ComfyUI version, devices, memory, queue and if ComfyUI-Connect is installed).
        /// Servers that are offline (or don't have ComfyUI-Connect) aren't used while others are available.
        /// Zero or less disables the periodic checks (a server is then marked as offline when a connection to it fails).
        /// </summary>
        public int StatusCheckSeconds = 30;

        /// <summary>
        /// The most jobs that may be ahead of a new job on a server that has (or is about to load) the models of its workflow, before an idle server is used instead (that has to load the models).
        /// Zero: always use an idle server if there is one.
        /// </summary>
        public int MaxAffinityQueue = 2;

        #endregion// Servers

        #region Workflows

        /// <summary>
        /// The folder where the workflows are stored (API format json files, as saved by "Workflow > Save API Endpoint" or "Export (API)").
        /// The workflow name is the file name without the ".json" extension.
        /// Variables can be used and with "$(" and ends with ")", ex: "$(ExecutableDir)/ComfyUi".
        /// </summary>
        public String WorkflowFolder = "ComfyUiWorkflows";

        /// <summary>
        /// If true, a workflow is uploaded (saved) to the ComfyUI-Connect server the first time it's used.
        /// If false, the workflow must already exist on the server (with the same name).
        /// </summary>
        public bool UploadWorkflows = true;

        /// <summary>
        /// Folders with workflows for the task methods (TextToImage, ImagesToImage, TextToVideo, ImagesToVideo, TextToMusic, TextToSpeech, TextToSound, ImagesTo3D and ImageToSvg).
        /// All "*.json" files (API format workflows) in each folder are loaded, analyzed and added when the service is created, see ComfyUiService.AddWorkflows.
        /// The workflow name is the file name without the ".json" extension, a workflow in a later folder replaces one with the same name in an earlier folder.
        /// Variables can be used and with "$(" and ends with ")", ex: "$(ExecutableDir)/ComfyUi".
        /// A folder can also be a file mask, ex: "$(ExecutableDir)/ComfyUi/image_*.json".
        /// </summary>
        public String[] TaskWorkflowFolders;

        /// <summary>
        /// The name of the default text to image workflow (used when no workflow / model is specified).
        /// If null, empty or not available (anymore), the first text to image workflow in alphabetical order is used.
        /// </summary>
        public String DefaultTextToImage;

        /// <summary>
        /// The name of the default images to image (image edit) workflow (used when no workflow / model is specified).
        /// If null, empty or not available (anymore), the first images to image workflow in alphabetical order is used.
        /// </summary>
        public String DefaultImagesToImage;

        /// <summary>
        /// The default width in pixels of an image created using IAiImageGenService.TextToImage or IAiImageEditService.ImageToImage (used when no width is specified).
        /// </summary>
        public int DefaultImageWidth = 1280;

        /// <summary>
        /// The default height in pixels of an image created using IAiImageGenService.TextToImage or IAiImageEditService.ImageToImage (used when no height is specified).
        /// </summary>
        public int DefaultImageHeight = 720;

        #endregion// Workflows

        #region Subgraphs

        /// <summary>
        /// If true, all inputs of (top level) subgraphs are annotated automatically when a workflow is loaded.
        /// The API format doesn't contain the subgraphs (they are flattened), so the UI format workflow (with the same name) is required, see UiWorkflowFolder and FetchUiWorkflows.
        /// Each subgraph input becomes a tag named from the label (or name) of the subgraph input, ex: a subgraph input labeled "seed" can be set using a property named "Seed".
        /// </summary>
        public bool AnnotateSubgraphInputs = true;

        /// <summary>
        /// Optional folder with UI format workflows (as saved by ComfyUI using "Workflow > Save"), the file name must match the API format workflow.
        /// Variables can be used and with "$(" and ends with ")".
        /// If null or if the file doesn't exist, the UI workflow is fetched from the ComfyUI server if FetchUiWorkflows is true.
        /// </summary>
        public String UiWorkflowFolder;

        /// <summary>
        /// If true, the UI format workflow is fetched from the ComfyUI server (the user's saved workflows, "workflows/[name].json"), unless found in the UiWorkflowFolder.
        /// </summary>
        public bool FetchUiWorkflows = true;

        #endregion// Subgraphs
    }

}
