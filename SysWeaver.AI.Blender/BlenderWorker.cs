using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// A headless Blender process running the worker script (sw_blender_server.py), connected to the service using a loopback TCP connection.
    /// Requests and responses are JSON objects, one per line.
    /// Only one request at a time (the caller must make sure of that).
    /// </summary>
    sealed class BlenderWorker : IDisposable
    {
        public override string ToString() => String.Concat("Blender worker #", Id, " (pid ", Pid, ")");

        BlenderWorker(int id, Process process, TcpClient client, StreamReader reader, StreamWriter writer, String version, Queue<String> log)
        {
            Log = log;
            Id = id;
            Process = process;
            Client = client;
            Reader = reader;
            Writer = writer;
            Version = version;
            Pid = process.Id;
            LastUsed = Environment.TickCount64;
        }

        /// <summary>
        /// A sequence number of the worker (for logging).
        /// </summary>
        public readonly int Id;

        /// <summary>
        /// The process id of the Blender process.
        /// </summary>
        public readonly int Pid;

        /// <summary>
        /// The Blender version reported by the worker.
        /// </summary>
        public readonly String Version;

        /// <summary>
        /// The scene file used by the last request (the worker skips loading it again if unchanged).
        /// </summary>
        public String LastScene;

        /// <summary>
        /// When the worker was last used (Environment.TickCount64).
        /// </summary>
        public long LastUsed;

        readonly Process Process;
        readonly TcpClient Client;
        readonly StreamReader Reader;
        readonly StreamWriter Writer;
        long RequestId;
        int Disposed;

        /// <summary>
        /// The last lines written by Blender to stdout / stderr (used when the process fails).
        /// </summary>
        readonly Queue<String> Log;
        const int MaxLogLines = 40;

        /// <summary>
        /// True if the process is running and the connection is open.
        /// </summary>
        public bool IsAlive
        {
            get
            {
                if (Volatile.Read(ref Disposed) != 0)
                    return false;
                try
                {
                    return !Process.HasExited && Client.Connected;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// The last lines of output from the Blender process.
        /// </summary>
        public String GetLog()
        {
            lock (Log)
                return String.Join('\n', Log);
        }

        static void AddLog(Queue<String> log, String line)
        {
            if (line == null)
                return;
            lock (log)
            {
                log.Enqueue(line);
                while (log.Count > MaxLogLines)
                    log.Dequeue();
            }
        }

        /// <summary>
        /// Start a Blender process and wait for it to connect.
        /// </summary>
        /// <param name="id">The sequence number of the worker</param>
        /// <param name="blenderExe">The Blender executable</param>
        /// <param name="script">The full path of the worker script</param>
        /// <param name="extraArgs">Extra command line arguments (placed before "--python"), may be null</param>
        /// <param name="startTimeout">Max time to wait for the process to connect</param>
        /// <returns>The connected worker</returns>
        /// <exception cref="Exception">Blender failed to start or connect</exception>
        public static async Task<BlenderWorker> Start(int id, String blenderExe, String script, String[] extraArgs, TimeSpan startTimeout)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(1);
            Process process = null;
            var log = new Queue<String>();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                //  The worker must send this token, so that no other local process can pose as a worker
                var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                var si = new ProcessStartInfo(blenderExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(script),
                };
                var a = si.ArgumentList;
                a.Add("-b");
                a.Add("--factory-startup");
                //  Never run scripts embedded in .blend files
                a.Add("--disable-autoexec");
                a.Add("--python-exit-code");
                a.Add("1");
                if (extraArgs != null)
                {
                    foreach (var x in extraArgs)
                        a.Add(x);
                }
                a.Add("--python");
                a.Add(script);
                a.Add("--");
                a.Add("--port");
                a.Add(port.ToString());
                a.Add("--token");
                a.Add(token);
                process = new Process
                {
                    StartInfo = si,
                    EnableRaisingEvents = true,
                };
                process.OutputDataReceived += (s, e) => AddLog(log, e.Data);
                process.ErrorDataReceived += (s, e) => AddLog(log, e.Data);
                if (!process.Start())
                    throw new Exception("Failed to start " + blenderExe.ToQuoted());
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using var cts = new CancellationTokenSource(startTimeout);
                var acceptTask = listener.AcceptTcpClientAsync(cts.Token).AsTask();
                var exitTask = process.WaitForExitAsync(cts.Token);
                var done = await Task.WhenAny(acceptTask, exitTask).ConfigureAwait(false);
                if (done != acceptTask)
                {
                    if (process.HasExited)
                        throw new Exception(String.Concat("Blender exited with code ", process.ExitCode.ToString(), " before connecting, output:\n", JoinLog(log)));
                    throw new TimeoutException(String.Concat("Blender didn't connect within ", startTimeout.TotalSeconds.ToString(), " seconds, output:\n", JoinLog(log)));
                }
                var client = await acceptTask.ConfigureAwait(false);
                client.NoDelay = true;
                var stream = client.GetStream();
                var reader = new StreamReader(stream, new UTF8Encoding(false), false, 65536);
                var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536)
                {
                    NewLine = "\n",
                    AutoFlush = false,
                };
                String hello;
                try
                {
                    hello = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    client.Dispose();
                    throw new TimeoutException("Blender connected but didn't say hello");
                }
                var h = hello == null ? null : JsonNode.Parse(hello) as JsonObject;
                if ((h == null) || (h["hello"]?.GetValue<String>() != token))
                {
                    client.Dispose();
                    throw new Exception("Blender connected with an invalid hello message");
                }
                var w = new BlenderWorker(id, process, client, reader, writer, h["version"]?.GetValue<String>(), log);
                process = null;
                return w;
            }
            finally
            {
                listener.Stop();
                if (process != null)
                    Kill(process);
            }
        }

        static String JoinLog(Queue<String> log)
        {
            lock (log)
                return String.Join('\n', log);
        }

        static void Kill(Process p)
        {
            try
            {
                if (!p.HasExited)
                    p.Kill(true);
            }
            catch
            {
            }
            try
            {
                p.Dispose();
            }
            catch
            {
            }
        }

        static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>
        /// Convert tool parameters to the JSON sent to the worker (camel case names, null values are left out).
        /// </summary>
        /// <param name="p">The parameters, null for none</param>
        /// <returns>The JSON object</returns>
        public static JsonNode ToJson(Object p)
            => p == null ? new JsonObject() : JsonSerializer.SerializeToNode(p, p.GetType(), WriteOptions);

        /// <summary>
        /// Execute a command.
        /// </summary>
        /// <param name="cmd">The command name</param>
        /// <param name="scene">The full path of the scene file (may not exist), null for no scene</param>
        /// <param name="outFolder">The output folder (must exist)</param>
        /// <param name="p">The parameters of the command</param>
        /// <param name="timeout">Max time to wait for the response, the process is killed on a time out</param>
        /// <returns>The response</returns>
        /// <exception cref="TimeoutException">The command didn't complete in time</exception>
        /// <exception cref="IOException">The connection was lost (Blender crashed)</exception>
        public async Task<JsonObject> Call(String cmd, String scene, String outFolder, JsonNode p, TimeSpan timeout)
        {
            var id = ++RequestId;
            var req = new JsonObject
            {
                ["id"] = id,
                ["cmd"] = cmd,
                ["scene"] = scene,
                ["out"] = outFolder,
                ["params"] = p ?? new JsonObject(),
            };
            LastScene = scene;
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await Writer.WriteLineAsync(req.ToJsonString().AsMemory(), cts.Token).ConfigureAwait(false);
                await Writer.FlushAsync(cts.Token).ConfigureAwait(false);
                var line = await Reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null)
                {
                    Dispose();
                    throw new IOException("Blender closed the connection (crashed?), output:\n" + GetLog());
                }
                var res = JsonNode.Parse(line) as JsonObject;
                if (res == null)
                    throw new IOException("Invalid response from Blender");
                LastUsed = Environment.TickCount64;
                return res;
            }
            catch (OperationCanceledException)
            {
                Dispose();
                throw new TimeoutException(String.Concat("The Blender operation ", cmd.ToQuoted(), " didn't complete within ", timeout.TotalSeconds.ToString(), " seconds (the Blender process was stopped)"));
            }
            catch (IOException)
            {
                Dispose();
                throw;
            }
            catch (SocketException ex)
            {
                Dispose();
                throw new IOException("The connection to Blender failed (crashed?), output:\n" + GetLog(), ex);
            }
        }

        /// <summary>
        /// Stop the Blender process.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref Disposed, 1) != 0)
                return;
            //  Closing the connection makes the worker script (and Blender) exit, kill it if it doesn't exit at once
            try
            {
                Client.Dispose();
            }
            catch
            {
            }
            try
            {
                if (!Process.WaitForExit(2000))
                    Process.Kill(true);
            }
            catch
            {
            }
            try
            {
                Process.Dispose();
            }
            catch
            {
            }
        }
    }

}
