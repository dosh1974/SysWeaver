using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace SysWeaver.AI
{
    /// <summary>
    /// Finds the argument of a tool's method in the arguments a model gave (a json object with one property, the argument).
    /// The names are case sensitive. The json reader ignores names it doesn't know, so a name in the wrong case ("url" for "Url") would lose its value
    /// without a trace: it fails with an error that tells the right name instead, so the model can correct the call.
    /// </summary>
    static class AiToolArguments
    {
        /// <summary>
        /// Get the json of the argument
        /// </summary>
        /// <param name="data">The arguments from the model: a json object with the argument (whatever it's called when it's the only property), or with the members of
        /// the argument's object without the object around them ({"Url": ..} for {"args": {"Url": ..}})</param>
        /// <param name="type">The type of the argument</param>
        /// <param name="argName">The name of the argument</param>
        /// <returns>The json of the argument, null if there is none</returns>
        /// <exception cref="ArgumentException">The arguments aren't a json object, or have names that are unknown or in the wrong case</exception>
        public static Byte[] Get(BinaryData data, Type type, String argName)
        {
            if ((data == null) || data.ToMemory().IsEmpty)
                return null;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(data.ToMemory());
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("The arguments aren't valid json: " + ex.Message, ex);
            }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Null)
                    return null;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("The arguments must be a json object with the property " + argName.ToQuoted());
                var props = root.EnumerateObject().ToArray();
                if (props.Length <= 0)
                    return null;
                var members = GetMembers(type);
                JsonElement value;
                if ((props.Length == 1) && ((members == null) || (props[0].Value.ValueKind is JsonValueKind.Object or JsonValueKind.Null) && !members.ContainsKey(props[0].Name)))
                    value = props[0].Value;
                else if (props.Any(x => x.NameEquals(argName ?? "") && ((members == null) || (x.Value.ValueKind == JsonValueKind.Object))))
                    throw Unknown(props.Where(x => !x.NameEquals(argName)), [argName]);
                else if ((members != null) && props.Any(x => members.ContainsKey(x.Name)))
                    value = root;
                else
                    throw Unknown(props, members?.Keys ?? (IEnumerable<String>)[argName]);
                CheckCase(value, type);
                return Encoding.UTF8.GetBytes(value.GetRawText());
            }
        }

        static ArgumentException Unknown(IEnumerable<JsonProperty> props, IEnumerable<String> names)
            => new ArgumentException(String.Concat("Unknown arguments: ", String.Join(", ", props.Select(x => x.Name)), " (expected, case sensitive: ", String.Join(", ", names), ")"));

        /// <summary>
        /// Throws if an object (or an object in it) has a name that only differs in case from a member of its type
        /// </summary>
        /// <param name="e">The value</param>
        /// <param name="type">The type the value is read as</param>
        static void CheckCase(JsonElement e, Type type)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                var members = GetMembers(type);
                var value = members != null ? null : GetItemType(type, typeof(IDictionary<,>), 1) ?? GetItemType(type, typeof(IReadOnlyDictionary<,>), 1);
                if ((members == null) && (value == null))
                    return;
                foreach (var x in e.EnumerateObject())
                {
                    var t = value;
                    if ((members != null) && !members.TryGetValue(x.Name, out t))
                    {
                        var right = members.Keys.FirstOrDefault(y => String.Equals(y, x.Name, StringComparison.OrdinalIgnoreCase));
                        if ((right != null) && !e.TryGetProperty(right, out _))
                            throw new ArgumentException(String.Concat("Unknown property ", x.Name.ToQuoted(), ": the names are case sensitive, use ", right.ToQuoted()));
                        continue;
                    }
                    CheckCase(x.Value, t);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                var item = type.IsArray ? type.GetElementType() : GetItemType(type, typeof(IEnumerable<>), 0);
                if (item != null)
                    foreach (var x in e.EnumerateArray())
                        CheckCase(x, item);
            }
        }

        static Type GetItemType(Type type, Type generic, int index)
        {
            var i = type.IsGenericType && (type.GetGenericTypeDefinition() == generic) ? type : type.GetInterfaces().FirstOrDefault(x => x.IsGenericType && (x.GetGenericTypeDefinition() == generic));
            return i?.GetGenericArguments()[index];
        }

        static readonly ConcurrentDictionary<Type, Dictionary<String, Type>> Cache = new();

        /// <summary>
        /// The public fields and properties (names and types) of a type that is written as a json object, null for any other type (primitives, arrays, collections, types of
        /// the runtime)
        /// </summary>
        static Dictionary<String, Type> GetMembers(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsArray || !AiTool.IsObject(type) || typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
                return null;
            return Cache.GetOrAdd(type, static t =>
            {
                var m = new Dictionary<String, Type>(StringComparer.Ordinal);
                foreach (var x in t.GetMembers(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (x is FieldInfo f)
                        m.TryAdd(f.Name, f.FieldType);
                    else if ((x is PropertyInfo p) && (p.GetIndexParameters().Length <= 0))
                        m.TryAdd(p.Name, p.PropertyType);
                }
                return m;
            });
        }
    }
}
