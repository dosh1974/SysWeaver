using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;

namespace SysWeaver
{

    /// <summary>
    /// Apply to a public instance field or property to exclude it from <see cref="Config.ApplyConfig(Type, object, string, string)"/>
    /// (it's neither set from the config file nor listed in the generated config file comment).
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false)]
    public sealed class ConfigIgnoreAttribute : Attribute
    {
        /// <summary>
        /// Control whether the member is ignored by the config system.
        /// </summary>
        /// <param name="ignore">True to ignore the member, false to treat it as if the attribute wasn't present.</param>
        public ConfigIgnoreAttribute(bool ignore = true)
        {
            Ignore = ignore;
        }

        /// <summary>
        /// True if the member should be ignored by the config system.
        /// </summary>
        public readonly bool Ignore;
    }


    /// <summary>
    /// The system wide settings that can be specified in the "DefaultSystemConfig.json" and "ForcedSystemConfig.json" files
    /// (used as a template when those files are generated, see <see cref="Config"/>).
    /// </summary>
    public sealed class DefaultConfig
    {
        /// <summary>
        /// One or more paths to use for data (common to all users).
        /// Separate multiple paths with the platform path separator (';' on Windows, ':' on Unix).
        /// </summary>
        public String AllFolders { get; set; } = null;

        /// <summary>
        /// One or more paths to use for user specific data.
        /// Separate multiple paths with the platform path separator (';' on Windows, ':' on Unix).
        /// </summary>
        public String UserFolders { get; set; } = null;

        /// <summary>
        /// The folder to use for key files
        /// </summary>
        public String KeyFolder { get; set; } = null;

    }

    /// <summary>
    /// Get process wide configuration settings (key / value pairs) from JSON files, read once when the class is first used.
    /// Files are read in this order, later files override keys from earlier files:
    /// 1. "[CommonApplicationData]/SysWeaver/DefaultSystemConfig.json", system wide defaults (created with a commented template if missing).
    /// 2. "[ExecutableBase].Config.json", the application config (ex: "C:\MyApp\MyApp.Config.json").
    /// 3. "[CommonApplicationData]/SysWeaver/ForcedSystemConfig.json", system wide forced values (created with a commented template if missing).
    /// </summary>
    /// <remarks>
    /// Only the top level properties of the root JSON object are used. Comments and trailing commas are allowed.
    /// Keys are case insensitive. Supported values are strings, numbers, booleans, null and arrays of those.
    /// Parse errors are written to the console and otherwise ignored (the file or key is skipped).
    /// The system wide files (in "[CommonApplicationData]/SysWeaver", see <see cref="PathTemplate.CommonApplicationData"/>) are readable by everyone but only writable by admins / root:
    /// missing templates are only created by privileged processes (<see cref="Environment.IsPrivilegedProcess"/>, other processes just use the defaults),
    /// and privileged processes restrict existing files (Windows: owner Administrators, no inherited rules, read for Everyone; Linux: mode 0644)
    /// and remove Everyone rules that older versions added to the folder (Windows).
    /// Typical keys read through this class are folder settings (see <see cref="Folders"/>), ex: "AllFolders", "UserFolders", "KeyFolder", "FileHashFolders".
    /// </remarks>
    public static class Config
    {
        static Config()
        {
            if (Environment.IsPrivilegedProcess)
                RemoveEveryoneFromSystemConfigFolder();
            var keys = new Dictionary<string, Tuple<JsonValueKind, Object>>(StringComparer.Ordinal);
            //  System wide default config
            ReadConfig(keys, "DefaultSystemConfig.json", "This configuration is the defaults for all SysWeaver applications running on this system.\nThese settings can be overriden by the application in their '{exe}.Config.json' file.", typeof(DefaultConfig));
            //  Application config
            ReadConfig(keys, EnvInfo.ExecutableBase + ".Config.json");
            //  System wide forced config
            ReadConfig(keys, "ForcedSystemConfig.json", "This configuration is forced for all SysWeaver applications running on this system.\nThese settings can NOT be overriden by the application.\n\nMake sure to only include fields that you really want to enforce", typeof(DefaultConfig), true);
            Keys = keys.Freeze();
        }


        /// <summary>
        /// The XML doc summaries of members (from SysWeaver.Docs, if it's available), only needed when the comment of a new config file is made:
        /// set up at the first use, so that a process that reads its config doesn't load SysWeaver.Docs (or compile anything) for it.
        /// </summary>
        static class Summaries
        {
            static Summaries()
            {
                Type docType = null;
                try
                {
                    docType = TypeFinder.Get("SysWeaver.Docs.XmlDocExt, SysWeaver.Docs");
                }
                catch
                {
                }
                GetField = Make<FieldInfo>(docType);
                GetProperty = Make<PropertyInfo>(docType);
            }

            /// <summary>
            /// A delegate to the static XmlSummary method for a kind of member, or one that returns null if there is none
            /// </summary>
            static Func<T, String> Make<T>(Type docType) where T : class
            {
                try
                {
                    var m = docType?.GetMethod("XmlSummary", BindingFlags.Static | BindingFlags.Public, [typeof(T)]);
                    if (m != null)
                    {
                        if (Delegate.CreateDelegate(typeof(Func<T, String>), m, false) is Func<T, String> d)
                            return d;
                        //  Not a plain static method of the member that returns a string
                        var p = Expression.Parameter(typeof(T));
                        return Expression.Lambda<Func<T, String>>(Expression.Call(m, p), p).Compile();
                    }
                }
                catch
                {
                }
                return static x => null;
            }

            public static readonly Func<FieldInfo, String> GetField;
            public static readonly Func<PropertyInfo, String> GetProperty;
        }

        /// <summary>
        /// The folder of the system wide config files, "[CommonApplicationData]/SysWeaver"
        /// </summary>
        static readonly String SystemConfigFolder = Path.Combine(PathTemplate.CommonApplicationData, "SysWeaver");

#pragma warning disable CA1416 // Guarded by OperatingSystem checks

        /// <summary>
        /// Make a system wide config file readable by everyone but only writable by admins / root.
        /// Windows: owned by Administrators, no inherited rules, full control for SYSTEM and Administrators, read for Everyone.
        /// Linux: mode 0644 (files written by root are owned by root).
        /// Only changes the file if needed, failures are ignored (the process isn't allowed to change it).
        /// </summary>
        /// <param name="file">The config file</param>
        static void RestrictToAdmins(String file)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var fi = new FileInfo(file);
                    var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                    var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                    var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                    if (IsRestricted(fi.GetAccessControl(), admins, system))
                        return;
                    var s = new FileSecurity();
                    s.SetOwner(admins);
                    s.SetAccessRuleProtection(true, false);
                    s.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
                    s.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                    s.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, AccessControlType.Allow));
                    fi.SetAccessControl(s);
                    return;
                }
                if (OperatingSystem.IsLinux())
                {
                    const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                    if (File.GetUnixFileMode(file) != mode)
                        File.SetUnixFileMode(file, mode);
                }
            }
            catch
            {
            }
        }

        const FileSystemRights WriteRights = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

        /// <summary>
        /// True if the file is owned by admins / SYSTEM, doesn't inherit rules and only admins / SYSTEM may change it
        /// </summary>
        static bool IsRestricted(FileSecurity s, SecurityIdentifier admins, SecurityIdentifier system)
        {
            if (!s.AreAccessRulesProtected)
                return false;
            var owner = s.GetOwner(typeof(SecurityIdentifier));
            if ((owner != admins) && (owner != system))
                return false;
            foreach (FileSystemAccessRule x in s.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (x.AccessControlType != AccessControlType.Allow)
                    continue;
                if ((x.FileSystemRights & WriteRights) == 0)
                    continue;
                var id = x.IdentityReference;
                if ((id != admins) && (id != system))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Older versions gave Everyone full control of the system config folder ("C:\ProgramData\SysWeaver") itself,
        /// so anyone could delete (and recreate) the system wide config files, remove those rules (Windows only).
        /// The data folders in it (ex: "Shared") get their own rules (see <see cref="Folders"/>).
        /// </summary>
        static void RemoveEveryoneFromSystemConfigFolder()
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    return;
                var di = new DirectoryInfo(SystemConfigFolder);
                if (!di.Exists)
                    return;
                var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                var s = di.GetAccessControl();
                bool found = false;
                foreach (FileSystemAccessRule x in s.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                    if (x.IdentityReference == everyone)
                        found = true;
                if (!found)
                    return;
                s.PurgeAccessRules(everyone);
                di.SetAccessControl(s);
            }
            catch
            {
            }
        }

#pragma warning restore CA1416


        static readonly ConcurrentDictionary<Type, String> TypeComments = new ConcurrentDictionary<Type, string>();


        /// <summary>
        /// Read a JSON config file and assign its values to the matching public instance properties / fields of an object.
        /// </summary>
        /// <param name="ct">The type whose members are set (normally the type of <paramref name="config"/>).</param>
        /// <param name="config">The instance to update.</param>
        /// <param name="filename">The config file name, relative names are relative to "[CommonApplicationData]/SysWeaver".
        /// If the file doesn't exist and <paramref name="comment"/> is not null, a file containing an empty object, the comment and a list of the settable members (with defaults and XML doc summaries if SysWeaver.Docs is available) is created.</param>
        /// <param name="comment">Optional comment to write at the top of a generated file, if null no file is generated.</param>
        /// <remarks>
        /// Member names are matched case sensitively. Read only properties, init only fields and members marked with <see cref="ConfigIgnoreAttribute"/> are skipped.
        /// Only primitive numeric types, <see cref="String"/>, <see cref="Boolean"/>, <see cref="Decimal"/> and single dimension arrays of those are supported, other members are silently ignored.
        /// Values that can't be converted to the member type are ignored. Strings are converted to numbers using the invariant culture ('.' as the decimal separator, no thousands separators, ex: "1.5", "-3", "1e5").
        /// </remarks>
        public static void ApplyConfig(Type ct, object config, String filename, String comment = null)
        {
            var keys = new Dictionary<string, Tuple<JsonValueKind, Object>>(StringComparer.Ordinal);
            ReadConfig(keys, filename, comment, ct, true, true);
            if (keys.Count <= 0)
                return;
            MemberSetter setter = null;
            foreach (var x in keys)
            {
                var m = FindMember(ct, x.Key);
                if (m.Skip)
                    continue;
                setter ??= new MemberSetter(config);
                setter.Member = m;
                SetData(x.Value.Item1, x.Value.Item2, m.Type, setter.Set);
            }
        }

        /// <summary>
        /// What a key of a config file sets in a type: a public instance property (looked for first) or field
        /// </summary>
        sealed class ConfigMember
        {
            public ConfigMember(PropertyInfo property, FieldInfo field, Type type, bool skip)
            {
                Property = property;
                Field = field;
                Type = type;
                Skip = skip;
            }

            public readonly PropertyInfo Property;
            public readonly FieldInfo Field;

            /// <summary>
            /// The type of the property or field
            /// </summary>
            public readonly Type Type;

            /// <summary>
            /// True if the key sets nothing: no such member, a property that can't be written, an init only field or a member with <see cref="ConfigIgnoreAttribute"/>
            /// </summary>
            public readonly bool Skip;

            public static readonly ConfigMember None = new ConfigMember(null, null, null, true);
        }

        /// <summary>
        /// Sets the members of one object (one instance and one delegate for all the keys of a file)
        /// </summary>
        sealed class MemberSetter
        {
            public MemberSetter(Object config)
            {
                Config = config;
                Set = SetValue;
            }

            readonly Object Config;

            /// <summary>
            /// The member that <see cref="Set"/> sets
            /// </summary>
            public ConfigMember Member;

            public readonly Func<Object, bool> Set;

            bool SetValue(Object value)
            {
                try
                {
                    var m = Member;
                    if (m.Property != null)
                        m.Property.SetValue(Config, value);
                    else
                        m.Field.SetValue(Config, value);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// The members found per type and key (the keys without a member too), so that the lookups and the attributes are read once per type and key.
        /// The entries don't keep the type alive.
        /// </summary>
        static readonly ConditionalWeakTable<Type, MemberCache> TypeMembers = new ConditionalWeakTable<Type, MemberCache>();

        sealed class MemberCache
        {
            public readonly ConcurrentDictionary<String, ConfigMember> Members = new ConcurrentDictionary<String, ConfigMember>(StringComparer.Ordinal);

            /// <summary>
            /// The number of remembered keys (counting a concurrent dictionary takes all its locks)
            /// </summary>
            public int Count;
        }

        /// <summary>
        /// The most keys that are remembered per type (keys come from files: a type has a limited number of members, but files can have any keys)
        /// </summary>
        const int MaxRememberedKeys = 1024;

        /// <summary>
        /// Find what a key sets in a type, the same lookups as before (a property is looked for first, then a field; case sensitive)
        /// </summary>
        /// <param name="ct">The type</param>
        /// <param name="key">The key</param>
        /// <returns>The member, <see cref="ConfigMember.Skip"/> is true if the key sets nothing</returns>
        /// <exception cref="AmbiguousMatchException">The type has more than one property with the name (as before, not remembered)</exception>
        static ConfigMember FindMember(Type ct, String key)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            var cache = TypeMembers.GetValue(ct, static _ => new MemberCache());
            var members = cache.Members;
            if (members.TryGetValue(key, out var m))
                return m;
            m = ConfigMember.None;
            var p = ct.GetProperty(key, flags);
            if (p != null)
            {
                m = new ConfigMember(p, null, p.PropertyType, !p.CanWrite || (p.GetCustomAttribute<ConfigIgnoreAttribute>()?.Ignore ?? false));
            }
            else
            {
                var f = ct.GetField(key, flags);
                if (f != null)
                    m = new ConfigMember(null, f, f.FieldType, f.IsInitOnly || (f.GetCustomAttribute<ConfigIgnoreAttribute>()?.Ignore ?? false));
            }
            if ((Volatile.Read(ref cache.Count) < MaxRememberedKeys) && members.TryAdd(key, m))
                Interlocked.Increment(ref cache.Count);
            return m;
        }

        /// <summary>
        /// Read a JSON config file and assign its values to the matching public instance properties / fields of an object,
        /// see <see cref="ApplyConfig(Type, object, string, string)"/>.
        /// </summary>
        /// <typeparam name="T">The type whose members are set (the static type, not the runtime type of <paramref name="config"/>).</typeparam>
        /// <param name="config">The instance to update.</param>
        /// <param name="filename">The config file name, relative names are relative to "[CommonApplicationData]/SysWeaver".</param>
        /// <param name="comment">Optional comment to write at the top of a generated file, if null no file is generated.</param>
        public static void ApplyConfig<T>(T config, String filename, String comment = null)
            => ApplyConfig(typeof(T), config, filename, comment);

        static void ReadConfig(Dictionary<string, Tuple<JsonValueKind, Object>> keys, String name, String comment = null, Type dataType = null, bool createEmpty = false, bool caseSensitive = false)
        {
            try
            {
                //  System wide config files may only be written by admin / root (but read by everyone)
                bool isSystem = !Path.IsPathRooted(name);
                if (isSystem)
                    name = Path.Combine(SystemConfigFolder, name);
                if (!File.Exists(name))
                {
                    if (comment == null)
                        return;
                    //  The generated file only contains defaults, skip it if the process isn't allowed to create system wide config files
                    if (isSystem && !Environment.IsPrivilegedProcess)
                        return;
                    comment = String.Concat("/*\n * ", String.Join("\n * ", comment.Split('\n', StringSplitOptions.TrimEntries)), "\n*/\n\n");
                    String s;
                    if (createEmpty)
                    {
                        s = comment + "{\n\n\n}\n";
                    }else
                    {
                        var def = new DefaultConfig();
                        s = comment + JsonSerializer.Serialize(def, new JsonSerializerOptions
                        {
                            WriteIndented = true,
                        });
                    }

                    if (dataType != null)
                    {
                        var cache = TypeComments;
                        var setters = Setters;
                        var arraySetters = ArraySetters;
                        if (!cache.TryGetValue(dataType, out var typeComment))
                        {
                 

                            StringBuilder b = new StringBuilder();
                            var gf = Summaries.GetField;
                            var gp = Summaries.GetProperty;

                            void Add(String name, Type type, String com, bool haveDefault, Object def)
                            {
                                if (!(type.IsArray ? arraySetters : setters).ContainsKey(type))
                                    return;
                                b.Append(" * \"").Append(name).Append("\" : ").Append(type.Name);
                                if (haveDefault && (def != null))
                                {
                                    try
                                    {
                                        var x = JsonSerializer.Serialize(def);
                                        b.Append(" = ").Append(x);
                                    }
                                    catch
                                    {
                                    }
                                }
                                b.AppendLine();
                                if (com != null)
                                {
                                    var l = " *" + new string(' ', name.Length + 6);
                                    var cl = com.Split('\n', StringSplitOptions.TrimEntries);
                                    foreach (var x in cl)
                                        b.Append(l).AppendLine(x);
                                }
                                b.AppendLine(" *");
                            }

                            Object def = null;
                            try
                            {
                                def = Activator.CreateInstance(dataType);
                            }
                            catch
                            {
                            }
                            foreach (var m in dataType.GetMembers(BindingFlags.Public | BindingFlags.Instance))
                            {
                                {
                                    var d = m as FieldInfo;
                                    if (d != null)
                                    {
                                        if (d.IsInitOnly)
                                            continue;
                                        if (d.GetCustomAttribute<ConfigIgnoreAttribute>()?.Ignore ?? false)
                                            continue;
                                        bool have = def != null;
                                        Object val = null;
                                        try
                                        {
                                            if (have)
                                                val = d.GetValue(def);
                                        }
                                        catch
                                        {
                                            have = false;
                                        }
                                        Add(d.Name, d.FieldType, gf(d), have, val);
                                        continue;
                                    }
                                }
                                {
                                    var d = m as PropertyInfo;
                                    if (d != null)
                                    {
                                        if (!d.CanWrite)
                                            continue;
                                        if (d.GetCustomAttribute<ConfigIgnoreAttribute>()?.Ignore ?? false)
                                            continue;
                                        bool have = def != null;
                                        Object val = null;
                                        try
                                        {
                                            if (have)
                                                val = d.GetValue(def);
                                        }
                                        catch
                                        {
                                            have = false;
                                        }
                                        Add(d.Name, d.PropertyType, gp(d), have, val);
                                        continue;
                                    }
                                }
                            }
                            typeComment = b.ToString();
                            cache[dataType] = typeComment;
                        }
                        if (typeComment.Length > 0)
                            s = String.Concat(s, "\n\n/* Members that can be overridden\n * ==============================\n\n", typeComment, "*/");
                    }
                    try
                    {
                        //  The folder isn't made accessible to everyone (config files must not be writable by everyone)
                        if (PathExt.EnsureFolderExist(Path.GetDirectoryName(name)) != null)
                            return;
                        File.WriteAllText(name, s);
                        if (isSystem)
                            RestrictToAdmins(name);
                    }
                    catch
                    {
                    }
                    return;
                }
                //  Fix the permissions of existing files (ex: written by older versions, that made them writable by everyone)
                if (isSystem && Environment.IsPrivilegedProcess)
                    RestrictToAdmins(name);
                ReadFile(keys, name, caseSensitive);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Config - Warning: Failed to read config file " + name.ToFilename() + ", excpetion:");
                Console.WriteLine(ex);
            }
            finally
            {
            }
        }

        /// <summary>
        /// Files up to this size are read to a buffer on the stack
        /// </summary>
        const int StackFileBytes = 4096;

        /// <summary>
        /// Read the keys of a config file: the UTF-8 bytes of the file are parsed as they are (no text of the file, no document)
        /// </summary>
        /// <param name="keys">The keys are added to (or replaced in) this</param>
        /// <param name="name">The full name of the file</param>
        /// <param name="caseSensitive">False to lower case the keys</param>
        [SkipLocalsInit]
        static void ReadFile(Dictionary<string, Tuple<JsonValueKind, Object>> keys, String name, bool caseSensitive)
        {
            Span<Byte> stack = stackalloc Byte[StackFileBytes];
            Byte[] rented;
            int length;
            using (var h = FileExt.OpenShared(name))
                length = FileExt.ReadAll(h, stack, out rented);
            try
            {
                ReadOnlySpan<Byte> data = rented != null ? rented.AsSpan(0, length) : stack.Slice(0, length);
                var preamble = Encoding.UTF8.Preamble;
                if (data.StartsWith(preamble))
                    data = data.Slice(preamble.Length);
                //  Bytes that aren't valid UTF-8 are replaced as when a text is decoded (the file was read as text before)
                if (!Utf8.IsValid(data))
                    data = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data));
                ParseKeys(keys, data, name, caseSensitive);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Parse the top level properties of the root object of some JSON text (comments and trailing commas are allowed)
        /// </summary>
        /// <param name="keys">The keys are added to (or replaced in) this</param>
        /// <param name="data">The UTF-8 JSON text</param>
        /// <param name="name">The name of the file, for messages</param>
        /// <param name="caseSensitive">False to lower case the keys</param>
        /// <exception cref="JsonException">The text is not valid JSON (no key is used)</exception>
        /// <exception cref="InvalidOperationException">The root is not an object (no key is used)</exception>
        static void ParseKeys(Dictionary<string, Tuple<JsonValueKind, Object>> keys, ReadOnlySpan<Byte> data, String name, bool caseSensitive)
        {
            var options = new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            };
            //  All of the text must be valid before any key is used (it was parsed to a document before): one pass that makes nothing, it also counts the keys
            var check = new Utf8JsonReader(data, options);
            check.Read();
            var root = check.TokenType;
            int count = 0;
            while (check.Read())
            {
                if ((check.TokenType == JsonTokenType.PropertyName) && (check.CurrentDepth == 1))
                    ++count;
            }
            if (root != JsonTokenType.StartObject)
                throw new InvalidOperationException("The root of a config file must be an object, it is: " + root);
            keys.EnsureCapacity(keys.Count + count);
            var reader = new Utf8JsonReader(data, options);
            reader.Read();
            while (reader.Read() && (reader.TokenType == JsonTokenType.PropertyName))
            {
                var keyName = reader.GetString();
                reader.Read();
                try
                {
                    var prop = ParseValue(ref reader);
                    if (prop != null)
                        keys[caseSensitive ? keyName : keyName.FastToLower()] = prop;
                }
                catch (Exception ex2)
                {
                    Console.WriteLine("Config - Warning: Failed parsing key " + keyName.ToQuoted() + " in " + name.ToFilename() + ", excpetion:");
                    Console.WriteLine(ex2);
                    //  A value in an array failed: go on after the array
                    while (reader.CurrentDepth > 1)
                        reader.Read();
                }
            }
        }

        static readonly Tuple<JsonValueKind, Object> TrueValue = Tuple.Create(JsonValueKind.True, (Object)true);
        static readonly Tuple<JsonValueKind, Object> FalseValue = Tuple.Create(JsonValueKind.False, (Object)false);
        static readonly Tuple<JsonValueKind, Object> NullValue = Tuple.Create(JsonValueKind.Null, (Object)null);

        /// <summary>
        /// Parse the value that the reader is at
        /// </summary>
        /// <param name="reader">The reader, at the first token of the value. It's at the last token of the value when the method returns (if it throws: at the value, or in the array, that failed)</param>
        /// <returns>The value, null if it's not supported (an object, or an array with an object or an array in it)</returns>
        static Tuple<JsonValueKind, Object> ParseValue(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartArray:
                    {
                        //  The number of values up to the end, or up to the first value that isn't supported (a copy of the reader looks ahead)
                        var ahead = reader;
                        int len = 0;
                        bool supported = true;
                        while (ahead.Read())
                        {
                            var t = ahead.TokenType;
                            if (t == JsonTokenType.EndArray)
                                break;
                            if ((t == JsonTokenType.StartArray) || (t == JsonTokenType.StartObject))
                            {
                                supported = false;
                                break;
                            }
                            ++len;
                        }
                        var ar = supported ? new Tuple<JsonValueKind, Object>[len] : null;
                        for (int i = 0; i < len; ++i)
                        {
                            reader.Read();
                            //  (the values before one that isn't supported are parsed too, a value that fails is reported as before)
                            var e = ParseScalar(ref reader);
                            if (ar != null)
                                ar[i] = e;
                        }
                        //  To the end of the array
                        do
                        {
                            reader.Read();
                        }
                        while (reader.CurrentDepth > 1);
                        return supported ? Tuple.Create(JsonValueKind.Array, (Object)ar) : null;
                    }
                case JsonTokenType.StartObject:
                    reader.Skip();
                    return null;
            }
            return ParseScalar(ref reader);
        }

        /// <summary>
        /// Parse the text, number, flag or null that the reader is at
        /// </summary>
        static Tuple<JsonValueKind, Object> ParseScalar(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    return Tuple.Create(JsonValueKind.String, (Object)reader.GetString());
                case JsonTokenType.False:
                    return FalseValue;
                case JsonTokenType.True:
                    return TrueValue;
                case JsonTokenType.Null:
                    return NullValue;
                case JsonTokenType.Number:
                    var text = reader.ValueSpan;
                    if (text.IndexOfAny((Byte)'.', (Byte)'e', (Byte)'E') >= 0)
                        return Tuple.Create(JsonValueKind.Number, (Object)reader.GetDecimal());
                    if (text[0] == (Byte)'-')
                    {
                        if (reader.TryGetInt64(out var sv))
                            return Tuple.Create(JsonValueKind.Number, (Object)sv);
                    }
                    else
                    {
                        if (reader.TryGetUInt64(out var uv))
                            return Tuple.Create(JsonValueKind.Number, (Object)uv);
                    }
                    //  Outside the 64-bit integer range, still valid for decimal / floating point members
                    return Tuple.Create(JsonValueKind.Number, (Object)reader.GetDecimal());
            }
            return null;
        }

        static readonly IReadOnlyDictionary<String, Tuple<JsonValueKind, Object>> Keys;

        static bool SetData(JsonValueKind kind, Object data, Type type, Func<Object, bool> var)
            => (type.IsArray ? ArraySetters : Setters).TryGetValue(type, out var s) ? s(kind, data, var) : false;

        static readonly IReadOnlyDictionary<Type, Func<JsonValueKind, Object, Func<Object, bool>, bool>> Setters = new Dictionary<Type, Func<JsonValueKind, Object, Func<Object, bool>, bool>>
        {
            { typeof(Byte), (k, d, s) => TryParseUInt32(k, d, out var v) && (v <= Byte.MaxValue) && s((Byte)v) },
            { typeof(SByte), (k, d, s) => TryParseInt32(k, d, out var v) && (v >= SByte.MinValue) && (v <= SByte.MaxValue) && s((SByte)v) },
            { typeof(UInt16), (k, d, s) => TryParseUInt32(k, d, out var v) && (v <= UInt16.MaxValue) && s((UInt16)v) },
            { typeof(Int16), (k, d, s) => TryParseInt32(k, d, out var v) && (v >= Int16.MinValue) && (v <= Int16.MaxValue) && s((Int16)v) },
            { typeof(UInt32), (k, d, s) => TryParseUInt32(k, d, out var v) && s(v) },
            { typeof(Int32), (k, d, s) => TryParseInt32(k, d, out var v) && s(v) },
            { typeof(UInt64), (k, d, s) => TryParseUInt64(k, d, out var v) && s(v) },
            { typeof(Int64), (k, d, s) => TryParseInt64(k, d, out var v) && s(v) },
            { typeof(Single), (k, d, s) => TryParseSingle(k, d, out var v) && s(v) },
            { typeof(Double), (k, d, s) => TryParseDouble(k, d, out var v) && s(v) },
            { typeof(Decimal), (k, d, s) => TryParseDecimal(k, d, out var v) && s(v) },
            { typeof(String), (k, d, s) => TryParseString(k, d, out var v) && s(v) },
            { typeof(Boolean), (k, d, s) => TryParseBoolean(k, d, out var v) && s(v) },
        }.Freeze();


        static readonly IReadOnlyDictionary<Type, Func<JsonValueKind, Object, Func<Object, bool>, bool>> ArraySetters = new Dictionary<Type, Func<JsonValueKind, Object, Func<Object, bool>, bool>>
        {
            { typeof(Byte[]), (k, d, s) => TryParseArray<Byte>(k, d, out var v) && s(v) },
            { typeof(SByte[]), (k, d, s) => TryParseArray<SByte>(k, d, out var v) && s(v) },
            { typeof(UInt16[]), (k, d, s) => TryParseArray<UInt16>(k, d, out var v) && s(v) },
            { typeof(Int16[]), (k, d, s) => TryParseArray<Int16>(k, d, out var v) && s(v) },
            { typeof(UInt32[]), (k, d, s) => TryParseArray<UInt32>(k, d, out var v) && s(v) },
            { typeof(Int32[]), (k, d, s) => TryParseArray<Int32>(k, d, out var v) && s(v) },
            { typeof(UInt64[]), (k, d, s) => TryParseArray<UInt64>(k, d, out var v) && s(v) },
            { typeof(Int64[]), (k, d, s) => TryParseArray<Int64>(k, d, out var v) && s(v) },
            { typeof(Single[]), (k, d, s) => TryParseArray<Single>(k, d, out var v) && s(v) },
            { typeof(Double[]), (k, d, s) => TryParseArray<Double>(k, d, out var v) && s(v) },
            { typeof(Decimal[]), (k, d, s) => TryParseArray<Decimal>(k, d, out var v) && s(v) },
            { typeof(String[]), (k, d, s) => TryParseArray<String>(k, d, out var v) && s(v) },
            { typeof(Boolean[]), (k, d, s) => TryParseArray<Boolean>(k, d, out var v) && s(v) },
        }.Freeze();

        /// <summary>
        /// Number styles used when an integer is given as a string (culture independent).
        /// </summary>
        const NumberStyles IntegerStyles = NumberStyles.Integer;

        /// <summary>
        /// Number styles used when a floating point / decimal number is given as a string (culture independent, no thousands separators so that "1,5" fails instead of becoming 15).
        /// </summary>
        const NumberStyles FloatStyles = NumberStyles.Float;

        static bool TryParseString(JsonValueKind kind, Object data, out String value)
        {
            value = null;
            switch (kind)
            {
                case JsonValueKind.Null:
                    return true;
                //  Can't be represented as a string
                case JsonValueKind.Array:
                case JsonValueKind.Object:
                    return false;
            }
            value = data is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : data.ToString();
            return true;
        }
        static bool TryParseBoolean(JsonValueKind kind, Object data, out Boolean value)
        {
            if (kind == JsonValueKind.True)
            {
                value = true;
                return true;
            }
            if (kind == JsonValueKind.False)
            {
                value = false;
                return true;
            }
            value = default;
            return false;
        }
        static bool TryParseInt32(JsonValueKind kind, Object data, out Int32 value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? Int32.TryParse((data as String)?.Trim() ?? "", IntegerStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                var v = (Decimal)data;
                if (v != Math.Round(v))
                    return false;
                if (v > Int32.MaxValue)
                    return false;
                if (v < Int32.MinValue)
                    return false;
                value = (Int32)v;
                return true;
            }
            if (valType == typeof(Int64))
            {
                var v = (Int64)data;
                if (v > Int32.MaxValue)
                    return false;
                if (v < Int32.MinValue)
                    return false;
                value = (Int32)v;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                var v = (UInt64)data;
                if (v > Int32.MaxValue)
                    return false;
                value = (Int32)v;
                return true;
            }
            return false;
        }
        static bool TryParseUInt32(JsonValueKind kind, Object data, out UInt32 value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? UInt32.TryParse((data as String)?.Trim() ?? "", IntegerStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                var v = (Decimal)data;
                if (v != Math.Round(v))
                    return false;
                if (v > UInt32.MaxValue)
                    return false;
                if (v < UInt32.MinValue)
                    return false;
                value = (UInt32)v;
                return true;
            }
            if (valType == typeof(Int64))
            {
                var v = (Int64)data;
                if (v > UInt32.MaxValue)
                    return false;
                if (v < UInt32.MinValue)
                    return false;
                value = (UInt32)v;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                var v = (UInt64)data;
                if (v > UInt32.MaxValue)
                    return false;
                value = (UInt32)v;
                return true;
            }
            return false;
        }
        static bool TryParseInt64(JsonValueKind kind, Object data, out Int64 value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? Int64.TryParse((data as String)?.Trim() ?? "", IntegerStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                var v = (Decimal)data;
                if (v != Math.Round(v))
                    return false;
                if (v > Int64.MaxValue)
                    return false;
                if (v < Int64.MinValue)
                    return false;
                value = (Int64)v;
                return true;
            }
            if (valType == typeof(Int64))
            {
                value = (Int64)data;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                var v = (UInt64)data;
                if (v > Int64.MaxValue)
                    return false;
                value = (Int64)v;
                return true;
            }
            return false;

        }
        static bool TryParseUInt64(JsonValueKind kind, Object data, out UInt64 value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? UInt64.TryParse((data as String)?.Trim() ?? "", IntegerStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                var v = (Decimal)data;
                if (v != Math.Round(v))
                    return false;
                if (v > UInt64.MaxValue)
                    return false;
                if (v < UInt64.MinValue)
                    return false;
                value = (UInt64)v;
                return true;
            }
            if (valType == typeof(Int64))
            {
                var v = (Int64)data;
                if (v < 0)
                    return false;
                value = (UInt64)v;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                value = (UInt64)data;
                return true;
            }
            return false;
        }
        static bool TryParseDecimal(JsonValueKind kind, Object data, out Decimal value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? Decimal.TryParse((data as String)?.Trim() ?? "", FloatStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                value = (Decimal)data;
                return true;
            }
            if (valType == typeof(Int64))
            {
                var v = (Int64)data;
                value = (Decimal)v;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                var v = (UInt64)data;
                value = (Decimal)v;
                return true;
            }
            return false;

        }
        static bool TryParseDouble(JsonValueKind kind, Object data, out Double value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? Double.TryParse((data as String)?.Trim() ?? "", FloatStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                var v = (Decimal)data;
                value = (Double)v;
                return true;
            }
            if (valType == typeof(Int64))
            {
                var v = (Int64)data;
                value = (Double)v;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                var v = (UInt64)data;
                value = (Double)v;
                return true;
            }
            return false;

        }
        static bool TryParseSingle(JsonValueKind kind, Object data, out Single value)
        {
            value = default;
            if (kind != JsonValueKind.Number)
                return kind == JsonValueKind.String ? Single.TryParse((data as String)?.Trim() ?? "", FloatStyles, CultureInfo.InvariantCulture, out value) : false;
            var valType = data.GetType();
            if (valType == typeof(Decimal))
            {
                var v = (Decimal)data;
                value = (Single)v;
                return true;
            }
            if (valType == typeof(Int64))
            {
                var v = (Int64)data;
                value = (Single)v;
                return true;
            }
            if (valType == typeof(UInt64))
            {
                var v = (UInt64)data;
                value = (Single)v;
                return true;
            }
            return false;
        }

        static bool TryParseArray<T>(JsonValueKind kind, Object data, out T[] value)
        {
            value = default;
            var et = typeof(T);
            if (!Setters.ContainsKey(et))
                return false;
            if (kind == JsonValueKind.Null)
                return true;
            if (kind != JsonValueKind.Array)
                return false;
            var vars = (Tuple<JsonValueKind, Object>[])data;
            var l = vars.Length;
            var dest = new T[l];
            if (l > 0)
            {
                //  One setter for all the elements
                var set = new ElementSetter<T>(dest);
                for (int i = 0; i < l; ++i)
                {
                    var e = vars[i];
                    set.Index = i;
                    SetData(e.Item1, e.Item2, et, set.Set);
                }
            }
            value = dest;
            return true;
        }

        /// <summary>
        /// Sets the elements of an array (one instance and one delegate for all elements)
        /// </summary>
        sealed class ElementSetter<T>
        {
            public ElementSetter(T[] dest)
            {
                Dest = dest;
                Set = SetValue;
            }

            readonly T[] Dest;

            /// <summary>
            /// The element that <see cref="Set"/> sets
            /// </summary>
            public int Index;

            public readonly Func<Object, bool> Set;

            bool SetValue(Object value)
            {
                Dest[Index] = (T)value;
                return true;
            }
        }


        /// <summary>
        /// Try to get a config value as a string.
        /// Any value kind is converted to a string (null for a JSON null).
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetString(String key, out String value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseString(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a string, see <see cref="TryGetString(string, out String)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static String GetString(String key, String onFail = default) => TryGetString(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a boolean.
        /// Only JSON true / false values are accepted (not strings).
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetBoolean(String key, out Boolean value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseBoolean(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a boolean, see <see cref="TryGetBoolean(string, out Boolean)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static Boolean GetBoolean(String key, Boolean onFail = default) => TryGetBoolean(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a 32-bit signed integer.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetInt32(String key, out Int32 value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseInt32(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a 32-bit signed integer, see <see cref="TryGetInt32(string, out Int32)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static Int32 GetInt32(String key, Int32 onFail = default) => TryGetInt32(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a 32-bit unsigned integer.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetUInt32(String key, out UInt32 value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseUInt32(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a 32-bit unsigned integer, see <see cref="TryGetUInt32(string, out UInt32)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static UInt32 GetUInt32(String key, UInt32 onFail = default) => TryGetUInt32(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a 64-bit signed integer.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetInt64(String key, out Int64 value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseInt64(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a 64-bit signed integer, see <see cref="TryGetInt64(string, out Int64)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static Int64 GetInt64(String key, Int64 onFail = default) => TryGetInt64(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a 64-bit unsigned integer.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetUInt64(String key, out UInt64 value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseUInt64(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a 64-bit unsigned integer, see <see cref="TryGetUInt64(string, out UInt64)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static UInt64 GetUInt64(String key, UInt64 onFail = default) => TryGetUInt64(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a decimal.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetDecimal(String key, out Decimal value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseDecimal(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a decimal, see <see cref="TryGetDecimal(string, out Decimal)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static Decimal GetDecimal(String key, Decimal onFail = default) => TryGetDecimal(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a double precision floating point.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetDouble(String key, out Double value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseDouble(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a double precision floating point, see <see cref="TryGetDouble(string, out Double)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static Double GetDouble(String key, Double onFail = default) => TryGetDouble(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as a single precision floating point.
        /// JSON numbers must be in range (and integral for integer types), strings are parsed using the invariant culture.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The value, or the default value if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        public static bool TryGetSingle(String key, out Single value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseSingle(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as a single precision floating point, see <see cref="TryGetSingle(string, out Single)"/>.
        /// </summary>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static Single GetSingle(String key, Single onFail = default) => TryGetSingle(key, out var v) ? v : onFail;

        /// <summary>
        /// Try to get a config value as an array (the JSON value must be an array, or null which gives a null array).
        /// </summary>
        /// <typeparam name="T">The element type, must be one of the supported scalar types (primitive numeric, <see cref="Decimal"/>, <see cref="String"/> or <see cref="Boolean"/>).</typeparam>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="value">The array, or null if not found or not convertible.</param>
        /// <returns>True if the key exists and the value could be converted, else false.</returns>
        /// <remarks>Elements that can't be converted are left as the default value of <typeparamref name="T"/> (no failure is reported).</remarks>
        public static bool TryGetArray<T>(String key, out T[] value)
        {
            value = default;
            if (!Keys.TryGetValueLower(key, out var x))
                return false;
            return TryParseArray<T>(x.Item1, x.Item2, out value);
        }

        /// <summary>
        /// Get a config value as an array, see <see cref="TryGetArray{T}(string, out T[])"/>.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="key">The config key (case insensitive).</param>
        /// <param name="onFail">The value to return if the key doesn't exist or the value couldn't be converted.</param>
        /// <returns>The config value or <paramref name="onFail"/>.</returns>
        public static T[] GetArray<T>(String key, T[] onFail = default) => TryGetArray<T>(key, out var v) ? v : onFail;



    }

}



