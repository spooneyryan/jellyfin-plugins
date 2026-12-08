using System;
using System.Collections.Concurrent;
using System.IO;
using System.Xml;
using System.Xml.Serialization;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.TrackNames.Tests.Configuration;

/// <summary>
/// Jellyfin's settings serializer as the server has it (<c>MyXmlSerializer</c>: <see cref="XmlSerializer"/>, one per
/// type), so a test reads and writes the settings file the way the server does.
/// </summary>
internal sealed class XmlFileSerializer : IXmlSerializer
{
    private static readonly ConcurrentDictionary<Type, XmlSerializer> Serializers = new();

    public object? DeserializeFromStream(Type type, Stream stream)
    {
        using var reader = XmlReader.Create(stream);
        return Serializer(type).Deserialize(reader);
    }

    public void SerializeToStream(object obj, Stream stream)
    {
        using var writer = new XmlTextWriter(stream, null) { Formatting = Formatting.Indented };
        Serializer(obj.GetType()).Serialize(writer, obj);
    }

    public void SerializeToFile(object obj, string file)
    {
        using var stream = new FileStream(file, FileMode.Create, FileAccess.Write);
        SerializeToStream(obj, stream);
    }

    public object? DeserializeFromFile(Type type, string file)
    {
        using var stream = File.OpenRead(file);
        return DeserializeFromStream(type, stream);
    }

    public object? DeserializeFromBytes(Type type, byte[] buffer)
    {
        using var stream = new MemoryStream(buffer, writable: false);
        return DeserializeFromStream(type, stream);
    }

    private static XmlSerializer Serializer(Type type) => Serializers.GetOrAdd(type, static t => new XmlSerializer(t));
}
