using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace SysWeaver
{
    /// <summary>
    /// Resolve a "path" template to a full path.
    /// Variables in the template starts with "$(" and ends with ")".
    /// Variables can be any value of the Environment.SpecialFolder enum, or any of the ones in the supplied dictionary.
    /// Ex:
    /// "$(LocalApplicationData)\MyAppsData\StateBlockUntil.json"
    /// Some common folder variables:
    ///             $(CommonApplicationData) = The directory that serves as a common repository for application-specific data that is used by all users.
    ///             $(LocalApplicationData) = The directory that serves as a common repository for application-specific data that is used by the current, non-roaming user.
    ///             $(ApplicationData) = The directory that serves as a common repository for application-specific data for the current roaming user (typically settings that should be shared between systems).
    ///             $(MyPictures) = The My Pictures folder.
    /// Env info variables:
    ///             $(Executable) = Full path to the executable, ex: "C:\MyServices\MyService.exe"
    ///             $(ExeAppName) = Name of the executable, ex: "MyService" (this can be different from AppName)
    ///             $(ExecutableDir) = ExecutableDir, ex: "C:\MyServices"
    ///             $(ExecutableBase) = Full path to the executable, excluding it's extensions, ex: "C:\MyServices\MyService"
    ///             $(AppName) = Application name (defaults to exe app name, can be changed in config), ex: "MyService".
    ///             $(AppGuid) = A guid derived from the application assembly name (stable between runs)
    ///             $(AppDisplayName) = Friendly application name (defaults to de-camel cased exe app name, can be changed in config), ex: "My service".
    ///             $(MachineName) = Machine name, ex: "DESKTOP-324VHA".
    ///             $(KeyFolder) = The folder where keys are stored. ex: "C:\Keys".
    /// See <see cref="EnvInfo.TextVars"/> for all env info variables.
    /// </summary>
    public static class PathTemplate
    {
        /// <summary>
        /// The folder for application data shared by all users, this is what "$(CommonApplicationData)" resolves to.
        /// Windows (and other platforms): <see cref="Environment.SpecialFolder.CommonApplicationData"/>, ex: "C:\ProgramData".
        /// Linux: "/var/lib" (.NET returns "/usr/share", which is meant for read only data).
        /// </summary>
        /// <remarks>
        /// On Linux only root can create folders in "/var/lib", see <see cref="Folders"/> for how the SysWeaver folder is set up.
        /// </remarks>
        public static readonly String CommonApplicationData = OperatingSystem.IsLinux() ? "/var/lib" : Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        /// <summary>
        /// Resolve a "path" template to a full path.
        /// Variables in the template starts with "$(" and ends with ")".
        /// Variables can be any value of the Environment.SpecialFolder enum, or any of the ones in the supplied dictionary.
        /// Formatting as described in the TextTemplate type can be used ("$(*Var)" is useful for paths).
        /// Ex:
        /// "$(LocalApplicationData)\MyAppsData\StateBlockUntil.json"
        /// Some common folders:
        ///             $(CommonApplicationData) = The directory that serves as a common repository for application-specific data that is used by all users.
        ///             $(LocalApplicationData) = The directory that serves as a common repository for application-specific data that is used by the current, non-roaming user.
        ///             $(ApplicationData) = The directory that serves as a common repository for application-specific data for the current roaming user (typically settings that should be shared between systems).
        ///             $(MyPictures) = The My Pictures folder.
        /// </summary>
        /// <param name="template">The template, variables start with "$(" and ends with ")".</param>
        /// <param name="extra">Optional extra variables. If case insensitive is specified, the keys in this dictionary must be lower-cased (names are lower cased before the lookup)</param>
        /// <param name="caseInSensitive">If true the variable names is case in-sensitive</param>
        /// <param name="useEnv">If true, variables from EnvInfo.TextVars are available, examples:
        ///             $(Executable) = Full path to the executable, ex: "C:\MyServices\MyService.exe"
        ///             $(ExeAppName) = Name of the executable, ex: "MyService" (this can be different from AppName)
        ///             $(ExecutableDir) = ExecutableDir, ex: "C:\MyServices"
        ///             $(ExecutableBase) = Full path to the executable, excluding it's extensions, ex: "C:\MyServices\MyService"
        ///             $(AppName) = Application name (defaults to exe app name, can be changed in config), ex: "MyService".
        ///             $(AppGuid) = A guid derived from the application assembly name (stable between runs)
        ///             $(AppDisplayName) = Friendly application name (defaults to de-camel cased exe app name, can be changed in config), ex: "My service".
        ///             $(MachineName) = Machine name, ex: "DESKTOP-324VHA".
        ///             $(KeyFolder) = The folder where keys are stored. ex: "C:\Keys".
        /// </param>
        /// <returns>The resolved path (null or empty if <paramref name="template"/> is null or empty). The result is not made absolute (see <see cref="EnvInfo.MakeAbsoulte(string, bool)"/>).</returns>
        /// <remarks>
        /// Lookup order: special folders (<see cref="Environment.SpecialFolder"/> names), then <paramref name="extra"/>, then env info variables.
        /// Only defined special folder names are resolved as folders (numeric values are not).
        /// The special folder paths are read once per process (cached on first use), a folder that is changed (redirected) while the process runs is not seen.
        /// How unknown variables are handled is defined by <see cref="TextTemplate"/>.
        /// Parsed templates are cached per template string (thread safe, unbounded).
        /// Without <paramref name="extra"/> variables the resolved path is cached too (the same string instance is returned until an env info variable changes, ex: <see cref="EnvInfo.AppName"/>),
        /// with <paramref name="extra"/> variables the variables are evaluated on every call.
        /// </remarks>
        public static String Resolve(String template, IReadOnlyDictionary<String, String> extra = null, bool caseInSensitive = true, bool useEnv = true)
        {
            if (String.IsNullOrEmpty(template))
                return template;
            //  Cached per exact template text (only the variable names are case in-sensitive)
            var cache = caseInSensitive ? CachInSens : Cache;
            if (!cache.TryGetValue(template, out var entry))
            {
                entry = new Entry(new TextTemplate(template, "$(", ")", caseInSensitive), caseInSensitive);
                cache[template] = entry;
            }
            var t = entry.Template;
            if ((extra != null) && (extra.Count <= 0))
                extra = null;
            var env = useEnv ? (caseInSensitive ? EnvInfo.TextVarsCaseInsensitive : EnvInfo.TextVars) : null;
            if (extra == null)
            {
                //  Without extra variables the path only depends on the special folders (read once per process) and the env info variables:
                //  it's made once per template and set of env info variables (a new instance is made when any of them changes)
                var done = env != null ? entry.WithEnv : entry.FoldersOnly;
                if ((done != null) && ReferenceEquals(done.Vars, env))
                    return done.Path;
                done = new Resolved(env, ResolveNoExtra(t, env, caseInSensitive));
                if (env != null)
                    entry.WithEnv = done;
                else
                    entry.FoldersOnly = done;
                return done.Path;
            }
            //  With extra variables: what a name is (a special folder or not, its lower cased name) is looked up once per name of the template, the extra variables on every call
            if (useEnv)
            {
                //  extra and env
                return t.Get((Extra: extra, Env: env, Entry: entry), static (s, key) =>
                {
                    var n = s.Entry.GetName(key);
                    if (n.IsFolder)
                        return n.Folder;
                    if (s.Extra.TryGetValue(n.Lookup, out var val))
                        return val;
                    if (s.Env.TryGetValue(n.Lookup, out val))
                        return val;
                    return null;
                });
            }
            //  extra
            return t.Get((Extra: extra, Entry: entry), static (s, key) =>
            {
                var n = s.Entry.GetName(key);
                if (n.IsFolder)
                    return n.Folder;
                if (s.Extra.TryGetValue(n.Lookup, out var val))
                    return val;
                return null;
            });
        }

        /// <summary>
        /// Resolve a template without extra variables
        /// </summary>
        /// <param name="t">The template</param>
        /// <param name="env">The env info variables, null to only use the special folders</param>
        /// <param name="caseInSensitive">If true the variable names is case in-sensitive</param>
        /// <returns>The resolved path</returns>
        static String ResolveNoExtra(TextTemplate t, IReadOnlyDictionary<String, String> env, bool caseInSensitive)
        {
            if (env != null)
            {
                //  env
                if (caseInSensitive)
                {
                    return t.Get(env, static (vars, key) =>
                    {
                        if (TryGetFolder(key, true, out var folder))
                            return folder;
                        if (vars.TryGetValue(key.FastToLower(), out var val))
                            return val;
                        return null;
                    });
                }
                else
                {
                    return t.Get(env, static (vars, key) =>
                    {
                        if (TryGetFolder(key, false, out var folder))
                            return folder;
                        if (vars.TryGetValue(key, out var val))
                            return val;
                        return null;
                    });
                }
            }
        //  Only folders
            if (caseInSensitive)
            {
                return t.Get(key =>
                {
                    if (TryGetFolder(key, true, out var folder))
                        return folder;
                    return null;
                });
            }
            else
            {
                return t.Get(key =>
                {
                    if (TryGetFolder(key, false, out var folder))
                        return folder;
                    return null;
                });
            }
        }

        static bool TryGetFolder(String key, bool ignoreCase, out String folder)
        {
            folder = null;
            //  Only accept names (Enum.TryParse also accepts numbers and comma separated combinations)
            var k = key.AsSpan().TrimStart();
            if ((k.Length <= 0) || !Char.IsLetter(k[0]))
                return false;
            //  A single name without surrounding white space: Enum.TryParse only accepts the exact name (ordinal, or ordinal ignore case), a lookup of the names gives the same result.
            //  Else (white space to trim, comma separated combinations) the original parse
            var kl = key.Length;
            if ((key.IndexOf(',') < 0) && !Char.IsWhiteSpace(key[0]) && !Char.IsWhiteSpace(key[kl - 1]))
            {
                if (!(ignoreCase ? SpecialFolders.NamesIgnoreCase : SpecialFolders.Names).TryGetValue(key, out var f))
                    return false;
                folder = GetFolder(f);
                return true;
            }
            if (!Enum.TryParse<Environment.SpecialFolder>(key, ignoreCase, out var e))
                return false;
            if (!Enum.IsDefined(e))
                return false;
            folder = GetFolder(e);
            return true;
        }

        /// <summary>
        /// Get the path of a special folder (<see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/>, <see cref="CommonApplicationData"/> for CommonApplicationData), cached for the process.
        /// </summary>
        /// <remarks>
        /// The path is read at most once per folder (lock free after that): a folder that is changed (redirected) after its first use is not seen.
        /// An empty path (a folder that doesn't exist on this OS) is cached too.
        /// </remarks>
        /// <param name="f">A defined special folder</param>
        /// <returns>The path of the folder, empty if the folder doesn't exist on this OS</returns>
        static String GetFolder(Environment.SpecialFolder f)
        {
            var i = (uint)(int)f;
            var c = SpecialFolders.Paths;
            String p;
            if (i >= (uint)c.Length)
            {
                var s = SpecialFolders.SparsePaths;
                if (s.TryGetValue(f, out p))
                    return p;
                lock (c)
                {
                    if (!s.TryGetValue(f, out p))
                    {
                        p = ReadFolder(f);
                        s[f] = p;
                    }
                }
                return p;
            }
            p = Volatile.Read(ref c[i]);
            if (p != null)
                return p;
            //  Only one thread reads a path (GetFolderPath runs at most once per folder)
            lock (c)
            {
                p = c[i];
                if (p == null)
                {
                    p = ReadFolder(f);
                    Volatile.Write(ref c[i], p);
                }
            }
            return p;
        }

        static String ReadFolder(Environment.SpecialFolder f)
            => f == Environment.SpecialFolder.CommonApplicationData ? CommonApplicationData : Environment.GetFolderPath(f);

        /// <summary>
        /// The special folder names and the paths read so far.
        /// Set up when the first variable is looked up, not when the type is first used: every process reads <see cref="CommonApplicationData"/> (for its config) long before it resolves a template,
        /// and plain dictionaries are made much faster than frozen ones (resolved paths are kept per template, so the lookups are few).
        /// </summary>
        static class SpecialFolders
        {
            static SpecialFolders()
            {
                //  The names and the values are in the same order (both are sorted by value, names that share a value are next to each other)
                var names = Enum.GetNames<Environment.SpecialFolder>();
                var values = Enum.GetValues<Environment.SpecialFolder>();
                var byName = new Dictionary<String, Environment.SpecialFolder>(names.Length, StringComparer.Ordinal);
                var ignoreCase = new Dictionary<String, Environment.SpecialFolder>(names.Length, StringComparer.OrdinalIgnoreCase);
                int max = 0;
                for (int i = 0; i < names.Length; ++i)
                {
                    var v = values[i];
                    byName[names[i]] = v;
                    ignoreCase.TryAdd(names[i], v);
                    max = Math.Max(max, (int)v);
                }
                Names = byName;
                NamesIgnoreCase = ignoreCase;
                Paths = new String[max + 1];
            }

            /// <summary>
            /// All special folder names (including names that share a value, ex: Personal / MyDocuments), case sensitive (as Enum.TryParse). Only read after it's made.
            /// </summary>
            internal static readonly Dictionary<String, Environment.SpecialFolder> Names;

            /// <summary>
            /// All special folder names, case in-sensitive (as Enum.TryParse with ignoreCase). Only read after it's made.
            /// </summary>
            internal static readonly Dictionary<String, Environment.SpecialFolder> NamesIgnoreCase;

            /// <summary>
            /// The cached special folder paths, indexed by the enum value (null = not read yet)
            /// </summary>
            internal static readonly String[] Paths;

            /// <summary>
            /// Cached paths of special folders with a value outside <see cref="Paths"/> (not used by the current .NET values)
            /// </summary>
            internal static readonly ConcurrentDictionary<Environment.SpecialFolder, String> SparsePaths = new();
        }

        /// <summary>
        /// A resolved path and the env info variables that it was made with
        /// </summary>
        sealed class Resolved
        {
            public Resolved(IReadOnlyDictionary<String, String> vars, String path)
            {
                Vars = vars;
                Path = path;
            }

            /// <summary>
            /// The env info variables (the instance), null if only the special folders were used
            /// </summary>
            public readonly IReadOnlyDictionary<String, String> Vars;

            public readonly String Path;
        }

        /// <summary>
        /// What is kept per template text: the parsed template, the paths that don't depend on extra variables and the lower cased variable names
        /// </summary>
        sealed class Entry
        {
            public Entry(TextTemplate template, bool caseInSensitive)
            {
                Template = template;
                CaseInSensitive = caseInSensitive;
            }

            public readonly TextTemplate Template;

            readonly bool CaseInSensitive;

            /// <summary>
            /// The path made with the special folders and the env info variables
            /// </summary>
            public volatile Resolved WithEnv;

            /// <summary>
            /// The path made with the special folders only
            /// </summary>
            public volatile Resolved FoldersOnly;

            /// <summary>
            /// The variable names of the template that have been looked up (replaced when a name is added, never changed)
            /// </summary>
            volatile Name[] Names = [];

            /// <summary>
            /// What a variable name of the template is: looked up once per name, a template asks for the same name instance on every call.
            /// (The path of a special folder is read once per process, so it can be kept.)
            /// </summary>
            public Name GetName(String key)
            {
                var names = Names;
                foreach (var x in names)
                {
                    if (ReferenceEquals(x.Key, key))
                        return x;
                }
                var isFolder = TryGetFolder(key, CaseInSensitive, out var folder);
                var name = new Name(key, isFolder, folder, CaseInSensitive ? key.FastToLower() : key);
                //  A template has a fixed set of names, but don't grow for ever if the names aren't the same instances on every call
                if (names.Length < MaxNames)
                {
                    var n = new Name[names.Length + 1];
                    Array.Copy(names, n, names.Length);
                    n[names.Length] = name;
                    //  A name added by another thread at the same time may be lost (it's added again at its next use)
                    Names = n;
                }
                return name;
            }

            const int MaxNames = 16;
        }

        /// <summary>
        /// A variable name of a template
        /// </summary>
        sealed class Name
        {
            public Name(String key, bool isFolder, String folder, String lookup)
            {
                Key = key;
                IsFolder = isFolder;
                Folder = folder;
                Lookup = lookup;
            }

            /// <summary>
            /// The name as the template gives it (the instance)
            /// </summary>
            public readonly String Key;

            /// <summary>
            /// True if the name is a special folder
            /// </summary>
            public readonly bool IsFolder;

            /// <summary>
            /// The path of the special folder (may be empty: a folder that doesn't exist on this OS)
            /// </summary>
            public readonly String Folder;

            /// <summary>
            /// The name to look up in the variables: lower cased if the names are case in-sensitive
            /// </summary>
            public readonly String Lookup;
        }

        static readonly ConcurrentDictionary<String, Entry> Cache = new ConcurrentDictionary<String, Entry>(StringComparer.Ordinal);
        static readonly ConcurrentDictionary<String, Entry> CachInSens = new ConcurrentDictionary<String, Entry>(StringComparer.Ordinal);
    }

}
