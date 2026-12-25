using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters for the <see cref="ComfyUiCreateService"/>
    /// </summary>
    public sealed class ComfyUiCreateParams
    {
        /// <summary>
        /// The auth required to use the API's of the Create page.
        /// Empty = any logged in user (but no API keys), else comma separated tokens where at least one is required (ex: "Admin,Ops").
        /// The menu item is shown to all logged in users.
        /// </summary>
        public String Auth = "";
    }

    /// <summary>
    /// A workflow that can be selected on the Create page, only what the page needs (no file names, node details etc)
    /// </summary>
    public sealed class ComfyCreateWorkflow
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Name.ToQuoted(), " ", Type.ToString());

        /// <summary>
        /// The workflow name, use as <see cref="ComfyCreateRequest.Workflow"/>
        /// </summary>
        public String Name;

        /// <summary>
        /// The task that the workflow performs
        /// </summary>
        public ComfyTaskTypes Type;

        /// <summary>
        /// True if this is the default workflow for the task
        /// </summary>
        public bool IsDefault;

        /// <summary>
        /// The model (family) that the workflow uses, null if not recognized
        /// </summary>
        public String Model;

        /// <summary>
        /// The parameters that the workflow supports (respects), ex: "Prompt", "Seed", "Width"
        /// </summary>
        public String[] Parameters;

        /// <summary>
        /// The number of reference files (load image / audio nodes)
        /// </summary>
        public int FileCount;

        /// <summary>
        /// The negative prompt that is used when none is given
        /// </summary>
        public String NegativePrompt;

        /// <summary>
        /// What the workflow can do: the longest duration, the supported sizes, transparency and notes
        /// </summary>
        public ComfyWorkflowCaps Caps;
    }

    /// <summary>
    /// A completed creation of the Create page: the settings and the stats, the created file and the reference files aren't kept
    /// </summary>
    public sealed class ComfyCreateHistoryItem
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(FileName.ToQuoted(), " by ", Request?.ToString());

        /// <summary>
        /// The workflow and its parameters (with the seed that was used), without the reference files
        /// </summary>
        public ComfyCreateRequest Request;

        /// <summary>
        /// The names of the reference files, null if there were none
        /// </summary>
        public String[] ReferenceNames;

        /// <summary>
        /// When it started (UTC)
        /// </summary>
        public DateTime Start;

        /// <summary>
        /// How long it took in milliseconds, including the time in the queue
        /// </summary>
        public double Ms;

        /// <summary>
        /// The name of the created file
        /// </summary>
        public String FileName;

        /// <summary>
        /// The mime type of the created file
        /// </summary>
        public String Mime;

        /// <summary>
        /// The size of the created file in bytes
        /// </summary>
        public long Size;
    }

    /// <summary>
    /// What to create on the Create page: a workflow and the values of its parameters.
    /// The workflow decides the task, so the parameters of the other tasks are ignored.
    /// </summary>
    public sealed class ComfyCreateRequest
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Workflow.ToQuoted(), Prompt == null ? "" : (": " + ComfyParams.Shorten(Prompt)));

        /// <summary>
        /// The workflow name (required)
        /// </summary>
        public String Workflow;

        /// <summary>
        /// The prompt, null to use the workflow default
        /// </summary>
        [EditMultiline]
        [EditAllowNull]
        public String Prompt;

        /// <summary>
        /// The negative prompt, null to use the default (<see cref="ComfyCreateWorkflow.NegativePrompt"/>)
        /// </summary>
        [EditMultiline]
        [EditAllowNull]
        public String NegativePrompt;

        /// <summary>
        /// Let the workflow enhance the prompt
        /// </summary>
        public bool EnhancePrompt;

        /// <summary>
        /// The random seed, negative for a random one
        /// </summary>
        public long Seed = -1;

        /// <summary>
        /// The number of sampling steps, 0 to use the workflow default
        /// </summary>
        public int Steps;

        /// <summary>
        /// The width in pixels, 0 (with a height of 0) to use the workflow default
        /// </summary>
        public int Width;

        /// <summary>
        /// The height in pixels, 0 (with a width of 0) to use the workflow default
        /// </summary>
        public int Height;

        /// <summary>
        /// Make the background transparent
        /// </summary>
        public bool Transparent;

        /// <summary>
        /// The duration in seconds, 0 to use the workflow default
        /// </summary>
        public double Duration;

        /// <summary>
        /// The reference files (images or sounds) in the order of the workflow, with data (links are refused)
        /// </summary>
        public MemoryFile[] Files;

        /// <summary>
        /// The lyrics of music, null for none
        /// </summary>
        [EditMultiline]
        [EditAllowNull]
        public String Lyrics;

        /// <summary>
        /// A description of the voice of speech, null to use the workflow default
        /// </summary>
        [EditAllowNull]
        public String Voice;

        /// <summary>
        /// The size of the textures of a 3D model in pixels, 0 to use the workflow default
        /// </summary>
        public int TextureSize;

        /// <summary>
        /// The number of faces of a 3D model, 0 to use the workflow default
        /// </summary>
        public int FaceCount;

        /// <summary>
        /// Remove the background of the image before a 3D model is made
        /// </summary>
        public bool RemoveBackground = true;

        /// <summary>
        /// The temperature of an svg image, negative to use the workflow default
        /// </summary>
        public double Temperature = -1;

        /// <summary>
        /// The longest svg in tokens, 0 to use the workflow default
        /// </summary>
        public int MaxTokens;

        /// <summary>
        /// Give an svg image the aspect ratio of the picture (false: a square canvas)
        /// </summary>
        public bool CropToAspect = true;
    }
}
