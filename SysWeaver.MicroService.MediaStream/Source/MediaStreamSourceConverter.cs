using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Reads the source of a stream from the configuration of a service. The member "Type" selects what it is:
    /// "Url" (the default), "IpCamera", "WebCamera", "TestPattern", "Screen" or the name of a type that inherits from <see cref="MediaStreamSourceParams"/>, ex: "MyNamespace.MySource, MyAssembly".
    /// </summary>
    public sealed class MediaStreamSourceConverter : JsonConverter<MediaStreamSourceParams>
    {
        static readonly Dictionary<String, Type> Known = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Url", typeof(MediaStreamUrl) },
            { "IpCamera", typeof(MediaStreamIpCamera) },
            { "WebCamera", typeof(MediaStreamWebCamera) },
            { "TestPattern", typeof(MediaStreamTestPattern) },
            { "Screen", typeof(MediaStreamScreen) },
        };

        /// <summary>
        /// The configuration can't be used. The service manager ignores parameters that can't be read (the service would start without any streams),
        /// so the problem is kept until the stream is added, where it's an error.
        /// </summary>
        sealed class Invalid(String error) : MediaStreamSourceParams
        {
            public override IMediaStreamSource CreateSource(MediaStream stream, IMessageHost msg)
                => throw new ArgumentException("The source of the media stream " + stream.Name.ToQuoted() + " is invalid: " + error);
        }

        /// <inheritdoc/>
        public override MediaStreamSourceParams Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object)
                return new Invalid("an object is expected");
            String name = null;
            foreach (var p in e.EnumerateObject())
                if (p.NameEquals("Type") || p.NameEquals("$type"))
                    name = p.Value.ToString().Trim();
            var type = typeof(MediaStreamUrl);
            if (!String.IsNullOrEmpty(name) && !Known.TryGetValue(name, out type))
            {
                type = TypeFinder.Get(name);
                if ((type == null) || type.IsAbstract || !typeof(MediaStreamSourceParams).IsAssignableFrom(type))
                    return new Invalid("unknown type " + name.ToQuoted());
            }
            try
            {
                return (MediaStreamSourceParams)e.Deserialize(type, options);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                //  (the path of the member, not the message: that can have the value)
                return new Invalid("can't read " + ((ex as JsonException)?.Path ?? type.Name));
            }
        }

        /// <inheritdoc/>
        public override void Write(Utf8JsonWriter writer, MediaStreamSourceParams value, JsonSerializerOptions options)
        {
            var type = value.GetType();
            var name = type.FullName + ", " + type.Assembly.GetName().Name;
            foreach (var x in Known)
                if (x.Value == type)
                    name = x.Key;
            writer.WriteStartObject();
            writer.WriteString("Type", name);
            using var doc = JsonSerializer.SerializeToDocument(value, type, options);
            foreach (var p in doc.RootElement.EnumerateObject())
                p.WriteTo(writer);
            writer.WriteEndObject();
        }
    }
}
