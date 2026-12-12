using System.Collections.Generic;
using YamlDotNet.Serialization;

namespace Monitorio;

/// <summary>Thin YamlDotNet wrapper producing plain dictionaries and lists.</summary>
internal static class Yaml
{
    private static readonly ISerializer Serializer = new SerializerBuilder().Build();
    private static readonly IDeserializer Deserializer = new DeserializerBuilder().Build();

    public static string Serialize(object? value) => Serializer.Serialize(value);

    /// <summary>Parses a YAML document into string-keyed dictionaries, lists and scalars.</summary>
    public static Dictionary<string, object?> ParseDocument(string yaml)
    {
        var parsed = Normalize(Deserializer.Deserialize<object?>(yaml));
        return parsed as Dictionary<string, object?> ?? new Dictionary<string, object?>();
    }

    private static object? Normalize(object? value)
    {
        switch (value)
        {
            case IDictionary<object, object?> map:
                {
                    var result = new Dictionary<string, object?>();
                    foreach (var kv in map)
                    {
                        result[kv.Key?.ToString() ?? string.Empty] = Normalize(kv.Value);
                    }

                    return result;
                }

            case IList<object?> list:
                {
                    var result = new List<object?>();
                    foreach (var item in list)
                    {
                        result.Add(Normalize(item));
                    }

                    return result;
                }

            default:
                return value;
        }
    }
}
