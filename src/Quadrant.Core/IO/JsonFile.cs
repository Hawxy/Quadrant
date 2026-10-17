using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Quadrant.Core.IO;

/// <summary>Settings and status kept as JSON files that a reader never sees half written.</summary>
public static class JsonFile
{
    /// <summary>The file's value; null when it is missing, unreadable or not valid JSON.</summary>
    public static T? Load<T>(string path, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            // Sharing delete as well lets a writer replace the file while it is read.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(file, type);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes a temporary file beside <paramref name="path"/>, then moves it over the old one.</summary>
    public static void Save<T>(string path, T value, JsonTypeInfo<T> type)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, type));
        File.Move(temporary, path, overwrite: true);
    }
}
