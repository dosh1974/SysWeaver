using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// Run a call back every time a file changes, must be Disposed!
    /// </summary>
    public class OnFileChange : OnFileChangeBase
    {

        /// <summary>
        /// Run a call back every time a file changes, must be Disposed!
        /// </summary>
        /// <param name="filename">The file to monitor</param>
        /// <param name="onChange">The callback to execute when changed</param>
        /// <param name="delayMs">The delay in ms before invoking the onChange. 
        /// Some application may write a file using several operations, by ensuring that nothing has changed for a certain period, the odds are greater that the file is fully written</param>
        public OnFileChange(string filename, Action<string> onChange, int delayMs = 5000) : base(filename, delayMs)
        {
            C = onChange;
            Start();
        }

        readonly Action<string> C;

        /// <summary>
        /// Invokes the callback with the name of the file
        /// </summary>
        /// <returns>A completed task</returns>
        protected override Task Notify()
        {
            C(Name);
            return Task.CompletedTask;
        }
    }




    /// <summary>
    /// Run an async Task every time a file changes, must be Disposed!
    /// </summary>
    public class OnFileChangeAsync : OnFileChangeBase
    {

        /// <summary>
        /// Run an async Task every time a file changes, must be Disposed!
        /// </summary>
        /// <param name="filename">The file to monitor</param>
        /// <param name="onChange">The task to execute when changed</param>
        /// <param name="delayMs">The delay in ms before invoking the onChange. 
        /// Some application may write a file using several operations, by ensuring that nothing has changed for a certain period, the odds are greater that the file is fully written</param>
        public OnFileChangeAsync(string filename, Func<string, Task> onChange, int delayMs = 5000) : base(filename, delayMs)
        {
            C = onChange;
            Start();
        }

        readonly Func<string, Task> C;

        /// <summary>
        /// Invokes the callback with the name of the file and waits for it to complete
        /// </summary>
        /// <returns>The task of the callback</returns>
        protected override async Task Notify()
        {
            await C(Name).ConfigureAwait(false);
        }
    }


    /// <summary>
    /// Base class for monitoring a single file for changes (using a <see cref="FileSystemWatcher"/>), must be Disposed!
    /// When the file is created, changed or renamed to the monitored name, <see cref="Notify"/> is called once the file hasn't been written to for the specified delay.
    /// </summary>
    /// <remarks>
    /// Only one notification is pending / running at a time, changes made while waiting or while <see cref="Notify"/> is executing causes another wait and notification afterwards.
    /// If the folder of the file doesn't exist when the instance is created, a <see cref="DirectoryNotFoundException"/> is recorded in <see cref="LastExceptiion"/>,
    /// the file is monitored from when the folder is created (found by the safety check).
    /// Exceptions are never thrown from the background notification, they are recorded in <see cref="LastExceptiion"/> and <see cref="ExceptionCount"/>.
    /// Derived classes must call <see cref="Start"/> at the end of their constructor.
    /// A started instance is kept alive until it's disposed (also when nothing else references it).
    /// All instances for files in the same folder share one <see cref="FileSystemWatcher"/>.
    /// Every <see cref="SafetyCheckMs"/> the time and size of the file is compared to what was last seen, so a change is found even when no event is received
    /// (ex: the folder was created later, deleted and created again or replaced by another folder, the file is a link, a file system without change events, lost events).
    /// </remarks>
    public abstract class OnFileChangeBase : IDisposable
    {
        /// <summary>
        /// The name of the monitored file
        /// </summary>
        /// <returns>The file name as supplied to the constructor</returns>
        public override string ToString() => Name;

        /// <summary>
        /// Set up the monitoring (call <see cref="Start"/> to begin raising events)
        /// </summary>
        /// <param name="filename">The file to monitor, a relative path is relative to the current folder (the folder of the file must exist)</param>
        /// <param name="delayMs">The time in ms that the file must be unchanged (based on its last write time) before <see cref="Notify"/> is called</param>
        /// <exception cref="ArgumentException"><paramref name="filename"/> is null, empty or not a valid path (from <see cref="Path.GetFullPath(string)"/>)</exception>
        protected OnFileChangeBase(string filename, int delayMs = 5000)
        {
            Name = filename;
            DelayMs = delayMs;
            //  Use the full path, so that a file name without a folder is watched in the current folder
            var fullName = Path.GetFullPath(filename);
            Filter = Path.GetFileName(fullName);
            var folder = Path.GetDirectoryName(fullName);
            Folder = folder;
            Info = new FileInfo(fullName);
            //  What the file looks like now: the safety check compares to it
            try
            {
                ReadState(out SeenExists, out SeenTicks, out SeenLength);
            }
            catch
            {
            }
            //  (a file that exists is in a folder that exists)
            if ((!SeenExists) && !Directory.Exists(folder))
                Record(new DirectoryNotFoundException("The folder " + folder.ToQuoted() + " doesn't exist, the file " + fullName.ToQuoted() + " will not be monitored until the folder is created!"));
        }

        /// <summary>
        /// The interval in ms of the safety check: the time and size of every monitored file is compared to what was last seen (one file system call per file),
        /// and a watcher is created for a folder that had none or whose watcher stopped. This finds changes that gave no event.
        /// Default 5000, zero or less disables the check (then only events are used, as before 2026-12-29).
        /// </summary>
        public static int SafetyCheckMs
        {
            get => Volatile.Read(ref InternalSafetyCheckMs);
            set
            {
                Volatile.Write(ref InternalSafetyCheckMs, value);
                lock (Watches)
                    SetTimer();
            }
        }

        static int InternalSafetyCheckMs = 5000;

        /// <summary>
        /// The names in a folder are compared as the file system does (as the filter of a <see cref="FileSystemWatcher"/>)
        /// </summary>
        static readonly StringComparer NameComparer = (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        /// <summary>
        /// The watched folders (by full path), every started and not disposed instance is in one of them: that keeps the instances alive.
        /// Used as the lock for itself, <see cref="WatchList"/> and <see cref="CheckTimer"/>. Lock order: this, then a <see cref="FolderWatch"/>.
        /// </summary>
        static readonly Dictionary<String, FolderWatch> Watches = new Dictionary<String, FolderWatch>(NameComparer);

        /// <summary>
        /// The values of <see cref="Watches"/> (null: must be built again)
        /// </summary>
        static FolderWatch[] WatchList;

        static Timer CheckTimer;
        static int Checking;

        /// <summary>
        /// Start, change or stop the timer of the safety check (the lock of <see cref="Watches"/> must be held)
        /// </summary>
        static void SetTimer()
        {
            var ms = Volatile.Read(ref InternalSafetyCheckMs);
            var t = CheckTimer;
            if ((ms <= 0) || (Watches.Count <= 0))
            {
                if (t != null)
                {
                    CheckTimer = null;
                    t.Dispose();
                }
                return;
            }
            if (t == null)
                CheckTimer = new Timer(static _ => CheckAll(), null, ms, ms);
            else
                t.Change(ms, ms);
        }

        /// <summary>
        /// The safety check of all folders (one at a time)
        /// </summary>
        static void CheckAll()
        {
            if (Interlocked.CompareExchange(ref Checking, 1, 0) != 0)
                return;
            try
            {
                FolderWatch[] all;
                lock (Watches)
                {
                    all = WatchList;
                    if (all == null)
                    {
                        all = new FolderWatch[Watches.Count];
                        Watches.Values.CopyTo(all, 0);
                        WatchList = all;
                    }
                }
                foreach (var x in all)
                {
                    try
                    {
                        x.Check();
                    }
                    catch
                    {
                    }
                }
            }
            finally
            {
                Volatile.Write(ref Checking, 0);
            }
        }

        /// <summary>
        /// One watcher for all monitored files of a folder
        /// </summary>
        sealed class FolderWatch
        {
            public FolderWatch(String folder)
            {
                Folder = folder;
            }

            readonly String Folder;

            /// <summary>
            /// The instances by file name: one instance (the common case) or an array of them (never changed, replaced under the lock). Read by the events without a lock.
            /// It's only written to under the lock, so one lock inside it is enough.
            /// </summary>
            readonly System.Collections.Concurrent.ConcurrentDictionary<String, Object> ByName = new System.Collections.Concurrent.ConcurrentDictionary<String, Object>(1, 1, NameComparer);

            /// <summary>
            /// The number of names in <see cref="ByName"/>
            /// </summary>
            int NameCount;

            /// <summary>
            /// All instances (used under the lock)
            /// </summary>
            readonly List<OnFileChangeBase> Items = new List<OnFileChangeBase>(1);

            /// <summary>
            /// A copy of <see cref="Items"/> for use outside the lock, null if it must be made again (it's only needed by the safety check and when the watcher fails)
            /// </summary>
            OnFileChangeBase[] ItemsCopy;

            /// <summary>
            /// All instances as an array that is never changed (the lock must be held)
            /// </summary>
            OnFileChangeBase[] GetAll()
            {
                var all = ItemsCopy;
                if (all == null)
                {
                    all = Items.ToArray();
                    ItemsCopy = all;
                }
                return all;
            }

            /// <summary>
            /// The watcher, null if the folder doesn't exist (or the watcher couldn't be created)
            /// </summary>
            volatile FileSystemWatcher W;

            /// <summary>
            /// The filter of the watcher: the file name while only one name is monitored (the watcher drops the events of other files without allocating), else all files
            /// </summary>
            String Filter;

            /// <summary>
            /// The watcher reported an error that isn't a buffer overflow (ex: the folder was deleted): it must be created again
            /// </summary>
            volatile bool Broken;

            bool CreateFailed;

            /// <summary>
            /// True if no instance is left (the lock must be held)
            /// </summary>
            public bool IsEmpty => Items.Count <= 0;

            /// <summary>
            /// Add an instance and make sure the folder is watched (the lock must be held)
            /// </summary>
            public void Add(OnFileChangeBase x)
            {
                var name = x.Filter;
                if (!ByName.TryGetValue(name, out var o))
                {
                    ByName[name] = x;
                    ++NameCount;
                }
                else
                {
                    if (o is OnFileChangeBase[] list)
                        ByName[name] = (OnFileChangeBase[])[.. list, x];
                    else
                        ByName[name] = (OnFileChangeBase[])[(OnFileChangeBase)o, x];
                }
                Items.Add(x);
                ItemsCopy = null;
                var filter = (Filter == AllFiles) || (NameCount != 1) ? AllFiles : name;
                if ((W != null) && NameComparer.Equals(filter, Filter))
                    return;
                Filter = filter;
                Watch();
            }

            /// <summary>
            /// Remove an instance (the lock must be held), the watcher is closed when the last one is removed
            /// </summary>
            public void Remove(OnFileChangeBase x)
            {
                var name = x.Filter;
                if (ByName.TryGetValue(name, out var o))
                {
                    if (o is OnFileChangeBase[] list)
                    {
                        var i = Array.IndexOf(list, x);
                        if (i >= 0)
                        {
                            if (list.Length == 2)
                                ByName[name] = list[1 - i];
                            else
                            {
                                var n = new OnFileChangeBase[list.Length - 1];
                                Array.Copy(list, 0, n, 0, i);
                                Array.Copy(list, i + 1, n, i, n.Length - i);
                                ByName[name] = n;
                            }
                        }
                    }
                    else
                    {
                        if (ReferenceEquals(o, x) && ByName.TryRemove(name, out _))
                            --NameCount;
                    }
                }
                var items = Items;
                var at = items.LastIndexOf(x);
                if (at >= 0)
                {
                    //  The order doesn't matter: the last one takes its place
                    var last = items.Count - 1;
                    items[at] = items[last];
                    items.RemoveAt(last);
                    ItemsCopy = null;
                }
                if (items.Count > 0)
                    return;
                var w = W;
                W = null;
                w?.Dispose();
            }

            const String AllFiles = "*";

            /// <summary>
            /// Create a new watcher (the lock must be held), the old one is closed after the new one is running
            /// </summary>
            void Watch()
            {
                FileSystemWatcher w = null;
                try
                {
                    if (Directory.Exists(Folder))
                    {
                        w = new FileSystemWatcher(Folder);
                        w.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName;
                        w.InternalBufferSize = 1 << 15;
                        w.Filter = Filter;
                        w.Changed += OnEvent;
                        w.Created += OnEvent;
                        w.Renamed += OnRenamed;
                        w.Error += OnError;
                        w.IncludeSubdirectories = false;
                        w.EnableRaisingEvents = true;
                        CreateFailed = false;
                    }
                }
                catch (Exception ex)
                {
                    //  Ex: the limit of watchers of the system is reached. The safety check still finds changes, and tries again (only the first failure is recorded)
                    try
                    {
                        w?.Dispose();
                    }
                    catch
                    {
                    }
                    w = null;
                    if (!CreateFailed)
                    {
                        CreateFailed = true;
                        foreach (var x in Items)
                            x.Record(ex);
                    }
                }
                var old = W;
                W = w;
                Broken = false;
                try
                {
                    old?.Dispose();
                }
                catch
                {
                }
            }

            void OnEvent(object sender, FileSystemEventArgs e) => Dispatch(e.Name);

            void OnRenamed(object sender, RenamedEventArgs e) => Dispatch(e.Name);

            void Dispatch(String name)
            {
                if (name == null)
                    return;
                if (!ByName.TryGetValue(name, out var o))
                    return;
                if (o is OnFileChangeBase one)
                {
                    one.Trigger();
                    return;
                }
                foreach (var x in (OnFileChangeBase[])o)
                    x.Trigger();
            }

            /// <summary>
            /// The watcher lost events (its buffer overflowed) or stopped (ex: the folder was deleted): record it and check the files now
            /// </summary>
            void OnError(object sender, ErrorEventArgs e)
            {
                if (!ReferenceEquals(sender, W))
                    return;
                var ex = e.GetException();
                if (ex is not InternalBufferOverflowException)
                    Broken = true;
                //  Not on the thread of the watcher: the lock is needed, and it may be held by someone that is closing this watcher
                ThreadPool.QueueUserWorkItem(static s =>
                {
                    try
                    {
                        OnFileChangeBase[] all;
                        lock (s.Watch)
                            all = s.Watch.GetAll();
                        foreach (var x in all)
                            x.Record(s.Ex);
                        s.Watch.Check();
                    }
                    catch
                    {
                    }
                }, (Watch: this, Ex: ex), false);
            }

            /// <summary>
            /// The safety check: make sure the folder has a running watcher, then compare every file to what was last seen
            /// </summary>
            public void Check()
            {
                OnFileChangeBase[] all;
                lock (this)
                {
                    if (Items.Count <= 0)
                        return;
                    all = GetAll();
                    var w = W;
                    if ((w == null) || Broken || !w.EnableRaisingEvents)
                        Watch();
                }
                bool changed = false;
                foreach (var x in all)
                    changed |= x.CheckState();
                if (!changed)
                    return;
                //  A change without an event: the watcher may be on another folder (a renamed folder keeps its watcher), watch what has the name now
                lock (this)
                {
                    if (Items.Count > 0)
                        Watch();
                }
            }
        }


        /// <summary>
        /// Start raising change events.
        /// If the folder doesn't exist, the monitoring starts when it is created (see <see cref="SafetyCheckMs"/>).
        /// If the watcher of the folder can't be created (ex: the limit of the system is reached), the exception is recorded and only the safety check finds changes.
        /// </summary>
        protected void Start()
        {
            var folder = Folder;
            //  A path without a folder or a file name (ex: a drive) can't be monitored
            if (String.IsNullOrEmpty(folder) || String.IsNullOrEmpty(Filter))
                return;
            lock (Watches)
            {
                if ((State != StateNew) || (Interlocked.CompareExchange(ref State, StateStarted, StateNew) != StateNew))
                    return;
                if (!Watches.TryGetValue(folder, out var fw))
                {
                    fw = new FolderWatch(folder);
                    Watches.Add(folder, fw);
                    WatchList = null;
                }
                lock (fw)
                    fw.Add(this);
                SetTimer();
            }
        }

        /// <summary>
        /// Stop monitoring the file.
        /// A notification that is already pending may still be executed after this.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref State, StateDisposed) != StateStarted)
                return;
            lock (Watches)
            {
                var folder = Folder;
                if (!Watches.TryGetValue(folder, out var fw))
                    return;
                bool empty;
                lock (fw)
                {
                    fw.Remove(this);
                    empty = fw.IsEmpty;
                }
                if (!empty)
                    return;
                Watches.Remove(folder);
                WatchList = null;
                SetTimer();
            }
        }

        const int StateNew = 0;
        const int StateStarted = 1;
        const int StateDisposed = 2;

        /// <summary>
        /// <see cref="StateNew"/>, <see cref="StateStarted"/> (in a <see cref="FolderWatch"/>) or <see cref="StateDisposed"/>
        /// </summary>
        int State;

        /// <summary>
        /// The file name without the folder
        /// </summary>
        readonly String Filter;
        /// <summary>
        /// The full path of the folder (null for a path without a folder)
        /// </summary>
        readonly String Folder;
        /// <summary>
        /// The name of the monitored file (as supplied to the constructor)
        /// </summary>
        protected readonly String Name;
        readonly int DelayMs;

        /// <summary>
        /// Used to read the time and size of the file (one instance that is refreshed), also the lock for itself and the seen state
        /// </summary>
        readonly FileInfo Info;

        /// <summary>
        /// The file as it was at the last notification (or when the instance was created): the safety check looks for a difference
        /// </summary>
        bool SeenExists;
        long SeenTicks;
        long SeenLength;

        /// <summary>
        /// Read if the file exists, its last write time (UTC ticks) and its size (-1 if it doesn't exist). For a link the target is read.
        /// </summary>
        /// <exception cref="IOException">The file system failed to read the file information (not thrown for a file that doesn't exist: the time is then the year 1601)</exception>
        void ReadState(out bool exists, out long ticks, out long length)
        {
            var fi = Info;
            lock (fi)
            {
                fi.Refresh();
                FileSystemInfo x = fi;
                var a = fi.Attributes;
                if (((int)a != -1) && ((a & FileAttributes.ReparsePoint) != 0))
                {
                    //  A link: the file that changes is the target (not every reparse point is a link: null)
                    try
                    {
                        x = fi.ResolveLinkTarget(true) ?? x;
                    }
                    catch
                    {
                    }
                }
                ticks = x.LastWriteTimeUtc.Ticks;
                exists = x.Exists && (x is FileInfo);
                length = exists ? ((FileInfo)x).Length : -1;
            }
        }

        /// <summary>
        /// The safety check of this file: start a notification if the file isn't as it was last seen (and no notification is pending)
        /// </summary>
        /// <returns>True if a change was found</returns>
        bool CheckState()
        {
            if ((Volatile.Read(ref State) != StateStarted) || (Volatile.Read(ref Running) != 0))
                return false;
            bool exists;
            long ticks, length;
            try
            {
                ReadState(out exists, out ticks, out length);
            }
            catch
            {
                return false;
            }
            lock (Info)
            {
                if ((exists == SeenExists) && (ticks == SeenTicks) && (length == SeenLength))
                    return false;
                if (!exists)
                {
                    //  A removed file gives no notification (as there is no event for it), it does when it's back
                    SeenExists = false;
                    SeenTicks = ticks;
                    SeenLength = length;
                    return false;
                }
            }
            Trigger();
            return true;
        }

        void Record(Exception ex)
        {
            Ex = Tuple.Create(ex, DateTime.UtcNow);
            Interlocked.Increment(ref ExCount);
        }

        int Running;
        int Dirty;

        /// <summary>
        /// The file changed (an event or the safety check): start the wait for the notification, unless one is running (it then runs again afterwards).
        /// Never waits: it's called on the thread that reads the events of the folder.
        /// </summary>
        void Trigger()
        {
            Interlocked.Exchange(ref Dirty, 1);
            if (Interlocked.CompareExchange(ref Running, 1, 0) != 0)
                return;
            _ = Wait();
        }



        /// <summary>
        /// Called (on a thread pool thread) when the file has changed and then been unchanged for the delay.
        /// Any exception is caught and recorded.
        /// </summary>
        /// <returns>A task that completes when the notification is handled</returns>
        protected abstract Task Notify();


        /// <summary>
        /// The last exception caught (and when it was caught, UTC), null if no exception has been caught
        /// </summary>
        public Tuple<Exception, DateTime> LastExceptiion => Ex;

        /// <summary>
        /// The number of exceptions caught
        /// </summary>
        public long ExceptionCount => Interlocked.Read(ref ExCount);

        volatile Tuple<Exception, DateTime> Ex;
        long ExCount;

        /// <summary>
        /// Wait until the file hasn't been written to for the delay, then notify (gives up after 5 failures to read the file time).
        /// Repeats if a change event was received after the wait started or while notifying.
        /// </summary>
        /// <remarks>
        /// "Not written to for the delay" is the last write time compared to the clock. A file time ahead of the clock (a file server with another clock,
        /// a copy that kept the time of another machine) can't be compared: then the time and size must be unchanged for the delay.
        /// </remarks>
        async Task Wait()
        {
            for (; ; )
            {
                try
                {
                    Interlocked.Exchange(ref Dirty, 0);
                    var minAge = DelayMs;
                    var d = minAge;
                    //  The file as it is now and since when (only used for a file time ahead of the clock)
                    long sameTicks = 0;
                    long sameLength = 0;
                    long sameSince = 0;
                    bool haveSame = false;
                    try
                    {
                        ReadState(out _, out sameTicks, out sameLength);
                        sameSince = Environment.TickCount64;
                        haveSame = true;
                    }
                    catch
                    {
                    }
                    for (int err = 0; err < 5;)
                    {
                        await Task.Delay(d + 100).ConfigureAwait(false);
                        try
                        {
                            var now = DateTime.UtcNow.Ticks;
                            ReadState(out var exists, out var ticks, out var length);
                            bool ready;
                            if (ticks <= now)
                                ready = (now - ticks) >= (minAge * TimeSpan.TicksPerMillisecond);
                            else
                            {
                                var tick = Environment.TickCount64;
                                if ((!haveSame) || (ticks != sameTicks) || (length != sameLength))
                                {
                                    haveSame = true;
                                    sameTicks = ticks;
                                    sameLength = length;
                                    sameSince = tick;
                                }
                                ready = (tick - sameSince) >= minAge;
                            }
                            if (ready)
                            {
                                lock (Info)
                                {
                                    SeenExists = exists;
                                    SeenTicks = ticks;
                                    SeenLength = length;
                                }
                                //  Any change event after this point will cause another notification
                                Interlocked.Exchange(ref Dirty, 0);
                                try
                                {
                                    await Notify().ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    Record(ex);
                                }
                                break;
                            }
                        }
                        catch (Exception ex)
                        {
                            Record(ex);
                            ++err;
                        }
                        if (d > 1000)
                            d = 1000;
                    }
                }
                catch (Exception ex)
                {
                    Record(ex);
                }
                Interlocked.Exchange(ref Running, 0);
                //  A change event received while running (that didn't start a new wait) must be handled
                if (Volatile.Read(ref Dirty) == 0)
                    return;
                if (Interlocked.CompareExchange(ref Running, 1, 0) != 0)
                    return;
            }
        }

    }



    /// <summary>
    /// Reads a string from a text file and update it when the file is changed, optionally executes a callback every time a new value is read, must be Disposed!
    /// </summary>
    public class ManagedFileString : OnFileChangeBase
    {

        /// <summary>
        ///  Reads a string from a text file, and executes a callback every time it's changed, must be Disposed!
        /// </summary>
        /// <param name="filename">The file to monitor</param>
        /// <param name="onChange">The callback to execute when changed, the first non-empty trimmed line of text that doesn't start with a '#' is supplied.
        /// It's only invoked if the value differs from the current value (if the file has no such line, the current value is kept and nothing is invoked)</param>
        /// <param name="delayMs">The delay in ms before invoking the onChange.
        /// Some application may write a file using several operations, by ensuring that nothing has changed for a certain period, the odds are greater that the file is fully written</param> 
        /// <param name="invokeFirst">If true, any onChange is invoked in the constructor (if the file exist and have data).</param> 
        public ManagedFileString(string filename, Action<string> onChange = null, int delayMs = 1000, bool invokeFirst = true) : base(filename, delayMs)
        {
            C = onChange;
            if (File.Exists(filename))
            {
                try
                {
                    OnData(FileExt.ReadLines(filename), invokeFirst);
                }
                catch (Exception ex)
                {
                    Exceptions.OnException(ex);
                }
            }
            Start();
        }
        /// <summary>
        /// Collects exceptions caught when reading, parsing or in the callback.
        /// </summary>
        public readonly ExceptionTracker Exceptions = new ExceptionTracker();

        /// <summary>
        /// The current value (as read), null if no value has been read yet
        /// </summary>
        public String Data => Current;

        volatile String Current;

        readonly Action<string> C;

        /// <summary>
        /// Update the current value from the lines of the file (the first non-empty, non-comment line), invoke the callback if it changed
        /// </summary>
        void OnData(String[] data, bool invoke = true)
        {
            foreach (var x in data)
            {
                var l = x?.Trim();
                if (l.Length <= 0)
                    continue;
                if (l[0] == '#')
                    continue;
                if (Current.FastEquals(l))
                    return;
                Current = l;
                if (invoke)
                    C?.Invoke(l);
                return;
            }
        }

        /// <summary>
        /// Re-read the file and update the value (exceptions are recorded in <see cref="Exceptions"/>)
        /// </summary>
        /// <returns>A task that completes when the file is read</returns>
        protected override async Task Notify()
        {
            try
            {
                OnData(await FileExt.ReadLinesAsync(Name).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Exceptions.OnException(ex);
            }
        }
    }


    /// <summary>
    /// Contains a string value.
    /// Can be a string literal or a name of an existing file.
    /// If it's a file, the first non-empty line (after trimming) that doesn't start with a '#' is used.
    /// If the file content changes, the string value is re-read and the optional onChange callback is invoked.
    /// </summary>
    public sealed class ManagedString : IDisposable
    {
        /// <summary>
        /// Contains a string value.
        /// Can be a string literal or a name of an existing file.
        /// If it's a file, the first non-empty line (after trimming) that doesn't start with a '#' is used.
        /// If the file content changes, the string value is re-read and the optional onChange callback is invoked.
        /// </summary>
        /// <param name="value">The value of the string, or a name of an existing file (the file must exist when this is called to be treated as a file)</param>
        /// <param name="onChange">The callback to execute when changed (only used if the value is a file, it's not invoked for the initial value)</param>
        /// <param name="delayMs">The delay in ms before invoking the onChange.
        /// Some application may write a file using several operations, by ensuring that nothing has changed for a certain period, the odds are greater that the file is fully written</param>
        public ManagedString(String value, Action<string> onChange = null, int delayMs = 1000)
        {
            try
            {
                if (!String.IsNullOrEmpty(value))
                {
                    if (File.Exists(value))
                    {
                        Fs = new ManagedFileString(value, onChange, delayMs, false);
                        return;
                    }
                }
            }
            catch
            {
            }
            Fixed = value;
        }

        /// <summary>
        /// Stop monitoring the file (if any), the value of a file is lost (becomes null) after this
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref Fs, null)?.Dispose();
        }

        /// <summary>
        /// The current value, the literal value or the current value read from the file
        /// </summary>
        public String Value => Fs?.Data ?? Fixed;

        ManagedFileString Fs;
        readonly String Fixed;

    }


}
