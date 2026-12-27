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

        /// <summary>
        /// The most memory (in MB) used for the created files of all users, so the page can show them again after a refresh.
        /// The oldest files are dropped first, the newest file of each user last. The file that was created last is always kept.
        /// </summary>
        public int KeepFilesMb = 512;

        /// <summary>
        /// How long a created file is kept in memory (in hours), then only its settings and stats are kept
        /// </summary>
        public double KeepFilesHours = 24;
    }

    /// <summary>
    /// A ComfyUI server that can be selected on the Create page, without its address
    /// </summary>
    public sealed class ComfyCreateServer
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Index.ToString(), ": ", Name ?? "", IsOnline ? "" : " (not available)");

        /// <summary>
        /// The index of the server (1 is the first), use as <see cref="ComfyCreateRequest.ServerIndex"/>
        /// </summary>
        public int Index;

        /// <summary>
        /// The configured name, null if it has none
        /// </summary>
        public String Name;

        /// <summary>
        /// True if the server can be used
        /// </summary>
        public bool IsOnline;
    }

    /// <summary>
    /// The state of a creation of the Create page
    /// </summary>
    public enum ComfyCreateStates
    {
        /// <summary>
        /// Waits for the ones before it (of the same user)
        /// </summary>
        Waiting,
        /// <summary>
        /// Sent to the ComfyUI service (it can still wait for the jobs of others)
        /// </summary>
        Running,
        /// <summary>
        /// The file is created
        /// </summary>
        Done,
        /// <summary>
        /// Nothing was created, see <see cref="ComfyCreateHistoryItem.Error"/>
        /// </summary>
        Failed,
        /// <summary>
        /// The user stopped it
        /// </summary>
        Stopped,
    }

    /// <summary>
    /// The creations of a user
    /// </summary>
    public sealed class ComfyCreateHistory
    {
        /// <summary>
        /// Changes when a creation of the user changes, use with <see cref="ComfyUiCreateService.GetJobs"/> to wait for the next change
        /// </summary>
        public long Version;

        /// <summary>
        /// The time of the server (UTC)
        /// </summary>
        public DateTime Now;

        /// <summary>
        /// True if the settings and the stats of what is completed are kept when the service restarts
        /// </summary>
        public bool Keeps;

        /// <summary>
        /// Identifies the user (a hash), the page keeps the chosen reference files per user in the browser
        /// </summary>
        public String User;

        /// <summary>
        /// The creations, the newest first
        /// </summary>
        public ComfyCreateHistoryItem[] Items;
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
    /// A creation of the Create page: the settings, the state and the stats. The reference files aren't kept, the created file only in memory.
    /// </summary>
    public sealed class ComfyCreateHistoryItem
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(FileName.ToQuoted(), " by ", Request?.ToString());

        /// <summary>
        /// Identifies the creation
        /// </summary>
        public String Id;

        /// <summary>
        /// The state, a stored creation is always done
        /// </summary>
        public ComfyCreateStates State;

        /// <summary>
        /// Why nothing was created, null if it didn't fail
        /// </summary>
        public String Error;

        /// <summary>
        /// True if the created file is still in memory (<see cref="ComfyUiCreateService.GetFile"/>)
        /// </summary>
        public bool HasFile;

        /// <summary>
        /// The workflow and its parameters (with the seed that was used), without the reference files
        /// </summary>
        public ComfyCreateRequest Request;

        /// <summary>
        /// The names of the reference files, null if there were none
        /// </summary>
        public String[] ReferenceNames;

        /// <summary>
        /// When it started (UTC), when it was asked for while it waits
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
        /// Optional id of the creation, unique for the user: the same id sent again returns the same creation. Null for a new id.
        /// </summary>
        [EditAllowNull]
        public String Id;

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
        /// The ComfyUI server to use: 1 is the first server, 2 the second etc.
        /// 0 (the default), or a server that doesn't exist or isn't online: the service selects a server.
        /// </summary>
        public int ServerIndex;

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
