using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Compression;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The memories of all agents as a file (<see cref="AiModelsService.GetAgentMemoryJson"/>), merged into the memories of a server when it is uploaded
    /// </summary>
    public sealed class AiAgentMemoryFile
    {
        /// <summary>The value of <see cref="Format"/></summary>
        public const String FormatName = "SysWeaver.AgentMemory";

        /// <summary>What the file is: <see cref="FormatName"/></summary>
        public String Format;

        /// <summary>When it was made (UTC)</summary>
        public DateTime Created;

        /// <summary>The memories</summary>
        public AiAgentMemoryFileAgent[] Agents;

        static readonly JsonSerializerOptions Options = new()
        {
            IncludeFields = true, WriteIndented = true, PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>
        /// The memories of this server
        /// </summary>
        internal static async Task<AiAgentMemoryFile> Make()
        {
            var agents = new List<AiAgentMemoryFileAgent>();
            foreach (var name in AiAgentMemory.Names)
            {
                var entries = await AiAgentMemory.Get(name).GetEntries().ConfigureAwait(false);
                if (entries.Count > 0)
                    agents.Add(new AiAgentMemoryFileAgent
                    {
                        Name = name,
                        Entries = entries.Select(x => new AiAgentMemoryFileEntry { Key = x.H.Key, Desc = x.H.Desc, Updated = new DateTime(x.H.Last, DateTimeKind.Utc), Value = x.V }).ToArray(),
                    });
            }
            return new AiAgentMemoryFile { Format = FormatName, Created = DateTime.UtcNow, Agents = agents.ToArray() };
        }

        /// <summary>
        /// The json of the file
        /// </summary>
        internal byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, Options);

        /// <summary>
        /// Read a file and check every entry in it
        /// </summary>
        /// <param name="json">The json</param>
        /// <returns>The memories by their names, only those with entries</returns>
        /// <exception cref="ArgumentException">It isn't such a file, or something in it isn't valid</exception>
        internal static List<(String Name, KeyValueStorageAiMemory.MemEntry[] Entries)> Read(ReadOnlySpan<byte> json)
        {
            AiAgentMemoryFile file;
            try
            {
                file = JsonSerializer.Deserialize<AiAgentMemoryFile>(json.StartsWith("\uFEFF"u8) ? json[3..] : json, Options);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("The file isn't json: " + ex.Message, ex);
            }
            if (file?.Format != FormatName || file.Agents == null)
                throw new ArgumentException("The file isn't an agent memory (it has no " + FormatName.ToQuoted() + ")");
            var res = new List<(String, KeyValueStorageAiMemory.MemEntry[])>();
            var names = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in file.Agents)
            {
                var name = AiAgentMemory.CheckName(a?.Name) ?? throw new ArgumentException("A memory in the file has no name");
                if (!names.Add(name))
                    throw new ArgumentException("The memory " + name.ToQuoted() + " is in the file twice");
                try
                {
                    var entries = AiAgentMemory.Checked((a.Entries ?? []).Select(x => x?.ToEntry()));
                    if (entries.Length > 0)
                        res.Add((name, entries));
                }
                catch (ArgumentException ex)
                {
                    throw new ArgumentException("The memory " + name.ToQuoted() + ": " + ex.Message, ex);
                }
            }
            return res;
        }

        #region Merge

        sealed class ModelEntry
        {
            public String key;
            public String desc;
            public String value;
            public String updated;
        }

        static readonly JsonSerializerOptions ModelOptions = new(Options) { WriteIndented = false };

        static ModelEntry[] ForModel(IEnumerable<KeyValueStorageAiMemory.MemEntry> entries)
            => entries.Select(x => new ModelEntry { key = x.H.Key, desc = x.H.Desc, value = x.V, updated = new DateTime(x.H.Last, DateTimeKind.Utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }).ToArray();

        /// <summary>
        /// The instructions of the model that merges
        /// </summary>
        internal static readonly Lazy<String> MergePrompt = new(() =>
        {
            using var s = typeof(AiAgentMemoryFile).Assembly.GetManifestResourceStream("SysWeaver.AI.Prompts.AgentMemoryMerge.md") ?? throw new InvalidOperationException("The prompt that merges agent memories is missing");
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd().Replace("${MaxRecords}", AiMemoryLimits.MaxRecords.ToString(CultureInfo.InvariantCulture)).Replace("${MaxKeyLen}", AiMemoryLimits.MaxKeyLen.ToString(CultureInfo.InvariantCulture))
                .Replace("${MaxDescLen}", AiMemoryLimits.MaxDescLen.ToString(CultureInfo.InvariantCulture)).Replace("${MaxContentLen}", AiMemoryLimits.MaxContentLen.ToString(CultureInfo.InvariantCulture));
        });

        /// <summary>
        /// What the model gets: both versions of a memory
        /// </summary>
        internal static String MergeQuery(String name, IEnumerable<KeyValueStorageAiMemory.MemEntry> current, IEnumerable<KeyValueStorageAiMemory.MemEntry> uploaded)
            => "The memory of the agent " + name.ToQuoted() + ":\n\n" + JsonSerializer.Serialize(new { current = ForModel(current), uploaded = ForModel(uploaded) }, ModelOptions);

        /// <summary>
        /// The merged memory in the answer of the model
        /// </summary>
        /// <param name="answer">The answer: a json array, maybe with text or a code fence around it</param>
        /// <param name="current">The memory before</param>
        /// <param name="uploaded">The uploaded one</param>
        /// <exception cref="ArgumentException">The answer can't be used</exception>
        internal static KeyValueStorageAiMemory.MemEntry[] ReadMerged(String answer, IReadOnlyCollection<KeyValueStorageAiMemory.MemEntry> current, IReadOnlyCollection<KeyValueStorageAiMemory.MemEntry> uploaded)
        {
            int from = answer?.IndexOf('[') ?? -1, to = answer?.LastIndexOf(']') ?? -1;
            if (from < 0 || to < from)
                throw new ArgumentException("The AI answered no json array");
            ModelEntry[] entries;
            try
            {
                entries = JsonSerializer.Deserialize<ModelEntry[]>(answer.AsSpan(from, to - from + 1), ModelOptions);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("The AI's answer isn't valid json: " + ex.Message, ex);
            }
            var sources = current.Concat(uploaded).ToList();
            var newest = sources.Max(x => x.H.Last);
            var merged = AiAgentMemory.Checked(entries.Select(x =>
            {
                if (x == null)
                    throw new ArgumentException("The AI answered an empty entry");
                //  (an entry that is as it was keeps its exact time)
                var same = sources.Where(s => s.V == x.value?.Trim()).Select(s => s.H.Last).DefaultIfEmpty(0).Max();
                var day = DateTime.TryParseExact(x.updated, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d.Ticks : newest;
                return new KeyValueStorageAiMemory.MemEntry(x.key, x.desc, x.value) { H = { Last = same > 0 ? same : Math.Min(day, newest) } };
            }));
            //  Knowledge must not get lost: an answer that is much shorter than the longer of the two versions was cut or summed up
            static long Size(IEnumerable<KeyValueStorageAiMemory.MemEntry> list) => list.Sum(x => (long)x.V.Length);
            if (Size(merged) * 2 < Math.Max(Size(current), Size(uploaded)))
                throw new ArgumentException("The AI's answer has lost more than half of the memory");
            return merged;
        }

        /// <summary>
        /// True when everything uploaded is in the memory already, word for word
        /// </summary>
        internal static bool HasAll(IReadOnlyCollection<KeyValueStorageAiMemory.MemEntry> current, IEnumerable<KeyValueStorageAiMemory.MemEntry> uploaded)
            => uploaded.All(u => current.Any(c => c.H.Key.Equals(u.H.Key, StringComparison.OrdinalIgnoreCase) && c.V == u.V && c.H.Desc == u.H.Desc));

        #endregion//Merge
    }

    /// <summary>
    /// The memory of a kind of agent in an <see cref="AiAgentMemoryFile"/>
    /// </summary>
    public sealed class AiAgentMemoryFileAgent
    {
        /// <summary>The name of the memory</summary>
        public String Name;

        /// <summary>Its entries</summary>
        public AiAgentMemoryFileEntry[] Entries;
    }

    /// <summary>
    /// An entry of a memory in an <see cref="AiAgentMemoryFile"/>
    /// </summary>
    public sealed class AiAgentMemoryFileEntry
    {
        /// <summary>The key</summary>
        public String Key;

        /// <summary>What it holds, one line</summary>
        public String Desc;

        /// <summary>When it was last written (UTC)</summary>
        public DateTime Updated;

        /// <summary>The text</summary>
        public String Value;

        internal KeyValueStorageAiMemory.MemEntry ToEntry()
            => new(Key, Desc, Value) { H = { Last = Updated.Kind == DateTimeKind.Local ? Updated.ToUniversalTime().Ticks : Updated.Ticks } };
    }

    /// <summary>
    /// How far the merge of an uploaded agent memory is (<see cref="AiModelsService.GetAgentMemoryMerge"/>)
    /// </summary>
    public sealed class AiAgentMemoryMerge
    {
        /// <summary>True while it runs</summary>
        public bool Running;

        /// <summary>The name of the uploaded file, null when none was uploaded since the start of the server</summary>
        public String File;

        /// <summary>Why the file can't be used, null if it can</summary>
        public String Error;

        /// <summary>The memories in the file</summary>
        public AiAgentMemoryMergeAgent[] Agents = [];
    }

    /// <summary>
    /// The merge of one agent's memory
    /// </summary>
    public sealed class AiAgentMemoryMergeAgent
    {
        /// <summary>The name of the memory</summary>
        public String Name;

        /// <summary>"waiting", "merging", "merged" (by the AI), "added" (there was none before), "same" (everything uploaded was there already) or "failed" (the memory is as it was)</summary>
        public String State;

        /// <summary>The entries of the memory before</summary>
        public int Before;

        /// <summary>The entries in the file</summary>
        public int Uploaded;

        /// <summary>The entries of the memory now</summary>
        public int After;

        /// <summary>Why it failed</summary>
        public String Error;
    }

    public sealed partial class AiModelsService : IFileRepoContainer
    {
        #region Agent memory file

        /// <summary>
        /// The file repository that an <see cref="AiAgentMemoryFile"/> is uploaded to
        /// </summary>
        public const String AgentMemoryRepoKey = "AgentMemory";

        /// <summary>
        /// The largest file
        /// </summary>
        const int MaxAgentMemoryFile = 32 << 20;

        /// <summary>
        /// The memories that are merged at the same time, and how often one is merged when an agent changes it meanwhile
        /// </summary>
        const int ParallelMerges = 3, MergeTries = 3;

        IFileRepo[] InternalRepos;

        /// <inheritdoc />
        IFileRepo[] IFileRepoContainer.Repos => InternalRepos ??= [new AgentMemoryRepo(this)];

        /// <summary>
        /// The merge that runs or ran last, and the memories before it
        /// </summary>
        volatile AiAgentMemoryMerge Merge = new();
        volatile byte[] BeforeMerge;

        /// <summary>
        /// Download the memories of all agents (<see cref="AiAgentMemory"/>) as json. Upload it to the file repository "AgentMemory" of a server to merge it into the memories there.
        /// </summary>
        /// <param name="beforeMerge">True for the memories as they were before the last upload was merged (while the server runs)</param>
        /// <returns>The json file</returns>
        [WebApi]
        [WebApiAuth(Roles.DevAdminOps)]
        [WebApiRaw]
        public async Task<MemoryFile> GetAgentMemoryJson(bool beforeMerge = false)
        {
            if (beforeMerge)
                return new MemoryFile("AgentMemory.before.json", HttpServerTools.JsonMime, BeforeMerge ?? throw new HttpResponseException(404, "No agent memory was uploaded since the server started"));
            return new MemoryFile("AgentMemory.json", HttpServerTools.JsonMime, (await AiAgentMemoryFile.Make().ConfigureAwait(false)).ToJson());
        }

        /// <summary>
        /// How far the merge of the last uploaded agent memory is
        /// </summary>
        /// <returns>Its state</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        public AiAgentMemoryMerge GetAgentMemoryMerge() => Merge;

        /// <summary>
        /// Merge an uploaded file into the memories, in the background
        /// </summary>
        /// <param name="name">The name of the file</param>
        /// <param name="json">Its content</param>
        /// <param name="user">Who uploaded it (the tokens are recorded for them)</param>
        /// <returns>False when a merge runs already</returns>
        internal bool StartMerge(String name, byte[] json, String user)
        {
            var merge = new AiAgentMemoryMerge { File = name, Running = true };
            lock (Instances)
            {
                if (Merge.Running)
                    return false;
                Merge = merge;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    var agents = AiAgentMemoryFile.Read(json);
                    BeforeMerge = (await AiAgentMemoryFile.Make().ConfigureAwait(false)).ToJson();
                    merge.Agents = agents.Select(x => new AiAgentMemoryMergeAgent { Name = x.Name, State = "waiting", Uploaded = x.Entries.Length }).ToArray();
                    using var usage = AiUsageScope.Begin(user);
                    using var room = new SemaphoreSlim(ParallelMerges);
                    await Task.WhenAll(agents.Select(async (x, i) =>
                    {
                        await room.WaitAsync().ConfigureAwait(false);
                        var state = merge.Agents[i];
                        try
                        {
                            await MergeOne(state, x.Entries).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            state.Error = ex.Message;
                            state.State = "failed";
                        }
                        finally
                        {
                            room.Release();
                        }
                    })).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    merge.Error = ex.Message;
                }
                finally
                {
                    merge.Running = false;
                }
            });
            return true;
        }

        /// <summary>
        /// Merge the uploaded entries of one agent into its memory
        /// </summary>
        async Task MergeOne(AiAgentMemoryMergeAgent state, KeyValueStorageAiMemory.MemEntry[] uploaded)
        {
            var memory = AiAgentMemory.Get(state.Name);
            for (int i = 0; i < MergeTries; ++i)
            {
                var current = await memory.GetEntries().ConfigureAwait(false);
                state.Before = state.After = current.Count;
                if (current.Count > 0 && AiAgentMemoryFile.HasAll(current, uploaded))
                {
                    state.State = "same";
                    return;
                }
                state.State = "merging";
                var merged = current.Count == 0 ? uploaded : await AskToMerge(state.Name, current, uploaded).ConfigureAwait(false);
                if (await memory.TryReplace(current, merged).ConfigureAwait(false))
                {
                    state.After = merged.Length;
                    state.State = current.Count == 0 ? "added" : "merged";
                    return;
                }
            }
            throw new Exception("Agents changed the memory while it was merged: upload the file again when they are done");
        }

        /// <summary>
        /// Have an AI merge two versions of a memory: the default chat model of the first AI service that answers
        /// </summary>
        async Task<KeyValueStorageAiMemory.MemEntry[]> AskToMerge(String name, IReadOnlyCollection<KeyValueStorageAiMemory.MemEntry> current, IReadOnlyCollection<KeyValueStorageAiMemory.MemEntry> uploaded)
        {
            var failed = new List<String>();
            foreach (var service in Services)
            {
                if (String.IsNullOrEmpty(service.DefaultChatModel))
                    continue;
                try
                {
                    using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                    var res = await service.Complete(new AiCompletionRequest
                    {
                        SystemPrompt = AiAgentMemoryFile.MergePrompt.Value,
                        Messages = [new AiCompletionMessage { Role = AiCompletionRoles.User, Text = AiAgentMemoryFile.MergeQuery(name, current, uploaded) }],
                        Cancel = cancel.Token,
                    }).ConfigureAwait(false);
                    if (res?.FinishReason == AiCompletionFinishReasons.Length)
                        throw new Exception("The AI's answer was cut: the memory is too long for its model");
                    return AiAgentMemoryFile.ReadMerged(res?.Text, current, uploaded);
                }
                catch (Exception ex)
                {
                    failed.Add(service.Name + ": " + ex.Message);
                }
            }
            throw new Exception(failed.Count == 0 ? "There is no AI service with a chat model to merge with" : String.Join("; ", failed));
        }

        /// <summary>
        /// Takes an uploaded agent memory (see <see cref="FileUploaderService"/>)
        /// </summary>
        sealed class AgentMemoryRepo(AiModelsService service) : IFileRepo
        {
            /// <inheritdoc />
            public String Key => AgentMemoryRepoKey;

            /// <inheritdoc />
            public IReadOnlyList<FileHttpServerModuleFolder> ExposeFolders => null;

            /// <inheritdoc />
            public String UploadAuth => Roles.AdminOps;

            FileUploadResult Check(FileUploadInfo file)
                => !file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? FileUploadResult.RefuseExtension
                    : file.Length is <= 0 or > MaxAgentMemoryFile ? FileUploadResult.RefuseSize
                    : service.Merge.Running ? new FileUploadResult(FileUploadStatus.OperationInProgress) : FileUploadResult.Upload;

            /// <inheritdoc />
            public Task<FileUploadResult[]> CanFileBeUploaded(FileUploadInfo[] info, HttpServerRequest r)
                => Task.FromResult(info.Length > 1 ? info.Select(_ => new FileUploadResult(FileUploadStatus.MultipleFilesNotAllowed)).ToArray() : info.Select(Check).ToArray());

            /// <inheritdoc />
            public async Task<FileUploadResult> Upload(Stream s, FileUploadInfo file, HttpServerRequest r, ICompDecoder decoder)
            {
                var res = Check(file);
                if (res.Result != FileUploadStatus.Upload)
                    return res;
                //  (never more than the announced length, which was checked)
                using var data = new BoundedStream((int)file.Length);
                try
                {
                    using (s)
                        if (decoder != null)
                            await decoder.DecompressAsync(s, data).ConfigureAwait(false);
                        else
                            await s.CopyToAsync(data).ConfigureAwait(false);
                }
                catch when (data.Exceeded)
                {
                    return FileUploadResult.RefuseSize;
                }
                return service.StartMerge(file.Name, data.ToArray(), r?.Session?.Auth?.Username) ? FileUploadResult.None : new FileUploadResult(FileUploadStatus.OperationInProgress);
            }
        }

        /// <summary>
        /// A stream in memory that takes no more than a number of bytes
        /// </summary>
        sealed class BoundedStream(int max) : Stream
        {
            readonly MemoryStream Data = new();

            /// <summary>True when more was written</summary>
            public bool Exceeded;

            public byte[] ToArray() => Data.ToArray();

            /// <inheritdoc />
            public override bool CanRead => false;
            /// <inheritdoc />
            public override bool CanSeek => false;
            /// <inheritdoc />
            public override bool CanWrite => true;
            /// <inheritdoc />
            public override long Length => Data.Length;
            /// <inheritdoc />
            public override long Position { get => Data.Length; set => throw new NotSupportedException(); }
            /// <inheritdoc />
            public override void Flush()
            {
            }
            /// <inheritdoc />
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            /// <inheritdoc />
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            /// <inheritdoc />
            public override void SetLength(long value) => throw new NotSupportedException();
            /// <inheritdoc />
            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
            /// <inheritdoc />
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (Data.Length + buffer.Length > max)
                {
                    Exceeded = true;
                    throw new IOException("The data is larger than its announced length of " + max + " bytes");
                }
                Data.Write(buffer);
            }
        }

        #endregion//Agent memory file
    }
}
