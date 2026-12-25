using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters for <see cref="BlenderService"/>.
    /// </summary>
    public sealed class BlenderParams
    {
        /// <summary>
        /// The Blender executable, path variables like $(ProgramFiles) are resolved.
        /// Null or empty to find it: on Windows the newest "Blender Foundation\Blender x.y\blender.exe" in the program files folder,
        /// on macOS "/Applications/Blender.app/Contents/MacOS/Blender", else "blender" (found using PATH).
        /// </summary>
        public String BlenderExe;

        /// <summary>
        /// Extra command line arguments for Blender (placed before the "--python" argument), ex: ["--log-level", "0"].
        /// </summary>
        public String[] ExtraArgs;

        /// <summary>
        /// The max number of Blender operations that runs at the same time (one Blender process per running operation), more operations are queued.
        /// Only has an effect above 1 when <see cref="OneHeavyJob"/> is false.
        /// </summary>
        public int MaxConcurrent = 2;

        /// <summary>
        /// If true, an operation waits for all other heavy jobs on this machine (Blender operations and ComfyUI workflows of any SysWeaver process, see <see cref="HeavyJobGate"/>):
        /// only one runs at a time.
        /// </summary>
        public bool OneHeavyJob = true;

        /// <summary>
        /// An operation that waits longer than this number of seconds in the queue fails (the service is too busy).
        /// </summary>
        public int QueueTimeoutSeconds = 3600;

        /// <summary>
        /// An operation (ex: a render) that takes longer than this number of seconds fails, and its Blender process is killed.
        /// </summary>
        public int OperationTimeoutSeconds = 600;

        /// <summary>
        /// The max number of seconds a Blender process may take to start and connect to the service.
        /// </summary>
        public int StartTimeoutSeconds = 120;

        /// <summary>
        /// A Blender process that hasn't been used for this number of seconds is stopped (0 or less keeps them running).
        /// </summary>
        public int IdleTimeoutSeconds = 300;

        /// <summary>
        /// The auth required to use the tools (and web API's) of the service, except <see cref="BlenderService.ExecuteCode"/>.
        /// null = anyone, "" = any logged in user, else a comma separated list of tokens (one is required).
        /// </summary>
        public String Auth = "";

        /// <summary>
        /// The auth required to execute Python code in Blender (<see cref="BlenderService.ExecuteCode"/>).
        /// The code runs with the rights of the service process and can do anything that the process can (read and write files etc),
        /// only give this to trusted users.
        /// </summary>
        public String CodeAuth = "";

        /// <summary>
        /// The auth required to see the status of the service (<see cref="BlenderService.GetStatus"/>).
        /// </summary>
        public String StatusAuth = "Ops,Debug";

        /// <summary>
        /// Files created by Blender (renders, exports etc) are stored in the user storage (<see cref="Net.IUserStorageService"/>) of the user, when
        /// a user storage service is available and the request has a logged in user.
        /// Else they are stored in a folder in the app folders (<see cref="Folders.AllAppFolders"/>) that is served at this web folder.
        /// </summary>
        public String OutputWebFolder = "blender/files";

        /// <summary>
        /// The name of the folder (in each of the app folders) where files are stored when there is no user storage.
        /// </summary>
        public String OutputFolderName = "BlenderOutput";

        /// <summary>
        /// The auth required to download the files at <see cref="OutputWebFolder"/>.
        /// null = anyone, "" = any logged in user, else a comma separated list of tokens (one is required).
        /// </summary>
        public String OutputAuth = "";

        /// <summary>
        /// The name of the folder (in each of the app folders) where the scenes (.blend files) of the chats / sessions are kept.
        /// </summary>
        public String SceneFolderName = "BlenderScenes";

        /// <summary>
        /// Files in the output folders and scenes that haven't been accessed (read) for this number of days are deleted.
        /// </summary>
        public int MaxAgeDays = 90;

        /// <summary>
        /// The number of minutes between each check for old files.
        /// </summary>
        public int PruneIntervalMinutes = 60;

        /// <summary>
        /// Files larger than this are not stored in the user storage (they are stored in the output folder).
        /// </summary>
        public long MaxUserStorageFileSize = 256L << 20;
    }

}
