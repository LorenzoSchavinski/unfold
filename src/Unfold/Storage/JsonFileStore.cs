using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Unfold.Storage;

public static class JsonFileStore
{
    private static readonly int[] SaveRetryDelaysMs = { 25, 60 };
    public static string AppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Unfold");

    public static JsonSerializerOptions SerializerOptions { get; } = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T LoadOrDefault<T>(string filePath, Func<T> defaultFactory)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        if (defaultFactory is null)
        {
            throw new ArgumentNullException(nameof(defaultFactory));
        }

        if (!File.Exists(filePath))
        {
            return defaultFactory();
        }

        try
        {
            using FileStream stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            T? loaded = JsonSerializer.Deserialize<T>(stream, SerializerOptions);
            return loaded is null ? defaultFactory() : loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return defaultFactory();
        }
    }

    public static void SaveAtomic<T>(string filePath, T value)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        string fullPath = Path.GetFullPath(filePath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("Could not determine parent directory.", nameof(filePath));

        Directory.CreateDirectory(directory);

        string fileName = Path.GetFileName(fullPath);

        for (int attempt = 0; ; attempt++)
        {
            string tempPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, value, SerializerOptions);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, fullPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < SaveRetryDelaysMs.Length)
            {
                TryDeleteFile(tempPath);
                Thread.Sleep(SaveRetryDelaysMs[attempt]);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
