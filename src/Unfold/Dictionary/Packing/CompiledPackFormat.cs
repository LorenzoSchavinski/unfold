using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Unfold.Dictionary;

public static class CompiledPackFormat
{
    public const string EntriesFileName = "entries.bin";
    public const string KeysFileName = "keys.bin";
    public const string KanjiFileName = "kanji.bin";
    public const string ManifestFileName = "manifest.json";
    public const string TagsFileName = "tags.json";

    public const int CurrentContentVersion = 2;
    public const int CurrentIndexVersion = 3;

    public const int FormatVersion = 1;
    public const int EntriesFormatVersionV1 = 1;
    public const int EntriesFormatVersionV2 = 2;
    public const int EntriesFormatVersionV3 = 3;

    internal const byte TermEntryKind = 0;
    internal const byte RedirectEntryKind = 1;

    // ASCII tags per file so a misplaced or truncated file is rejected instead of misread.
    internal const uint EntriesMagic = 0x45444655; // "UFDE"
    internal const uint KeysMagic = 0x4B444655;    // "UFDK"
    internal const uint KanjiMagic = 0x4A444655;   // "UFDJ"
    internal const int HeaderSize = sizeof(uint) + sizeof(int);

    // Real entries hold a handful of tags or glosses; anything larger means corrupt data.
    private const int MaxStringArrayLength = 4096;
    private const int MinStringBytes = 1;

    internal static void WriteHeader(BinaryWriter writer, uint magic, int version = FormatVersion)
    {
        writer.Write(magic);
        writer.Write(version);
    }

    internal static int ReadHeader(BinaryReader reader, uint magic, string fileName, int maxVersion = FormatVersion)
    {
        if (reader.BaseStream.Length < HeaderSize || reader.ReadUInt32() != magic)
            throw new InvalidDataException($"{fileName} is not a compiled dictionary file.");

        int version = reader.ReadInt32();
        if (version < FormatVersion || version > maxVersion)
            throw new InvalidDataException($"{fileName} has unsupported format version {version}.");

        return version;
    }

    internal static bool TryReadHeaderVersion(string filePath, uint expectedMagic, out int version)
    {
        version = 0;
        if (!File.Exists(filePath))
            return false;

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < HeaderSize)
                return false;

            Span<byte> header = stackalloc byte[HeaderSize];
            int totalRead = 0;
            while (totalRead < HeaderSize)
            {
                int read = stream.Read(header[totalRead..]);
                if (read == 0)
                    return false;
                totalRead += read;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != expectedMagic)
                return false;

            version = BinaryPrimitives.ReadInt32LittleEndian(header[sizeof(uint)..]);
            return version > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void WriteTermRecordV3(BinaryWriter writer, DictionaryTermEntry entry)
    {
        writer.Write(entry.IsRedirect ? RedirectEntryKind : TermEntryKind);
        writer.Write(entry.Expression);
        writer.Write(entry.Reading);
        writer.Write(entry.PosMask);
        writer.Write(entry.Score);
        writer.Write(entry.Sequence);
        writer.Write((byte)entry.Flags);

        if (entry.IsRedirect)
        {
            WriteStrings(writer, entry.RedirectTargets ?? Array.Empty<string>());
            WriteStrings(writer, entry.RedirectReasons ?? Array.Empty<string>());
            return;
        }

        IReadOnlyList<string> defTags = entry.DefinitionTags ?? entry.Tags;
        IReadOnlyList<string> termTags = entry.TermTags ?? Array.Empty<string>();
        WriteStrings(writer, defTags);
        WriteStrings(writer, termTags);
        WriteStrings(writer, entry.Glosses);
    }

    internal static DictionaryTermEntry ReadTermRecord(
        BinaryReader reader,
        int entriesVersion,
        IReadOnlyDictionary<string, DictionaryTagInfo>? tagBank)
    {
        if (entriesVersion == EntriesFormatVersionV3)
            return ReadTermRecordV3(reader);

        byte kind = entriesVersion == EntriesFormatVersionV2
            ? reader.ReadByte()
            : TermEntryKind;
        ValidateEntryKind(kind);

        string expression = reader.ReadString();
        string reading = reader.ReadString();
        uint posMask = reader.ReadUInt32();
        int score = reader.ReadInt32();
        string[] first = ReadStrings(reader);
        string[] second = ReadStrings(reader);

        if (kind == RedirectEntryKind)
        {
            DictionaryEntryFlags redirectFlags = YomitanTagBank.ClassifyMetadataFlags(
                expression, Array.Empty<string>(), Array.Empty<string>(), tagBank);
            return new DictionaryTermEntry(
                expression, reading, Array.Empty<string>(), Array.Empty<string>(), posMask, score,
                first, second, Array.Empty<string>(), Array.Empty<string>(), 0, redirectFlags);
        }

        DictionaryEntryFlags flags = YomitanTagBank.ClassifyMetadataFlags(
            expression, first, Array.Empty<string>(), tagBank);
        return new DictionaryTermEntry(
            expression, reading, second, first, posMask, score,
            null, null, first, Array.Empty<string>(), 0, flags);
    }

    private static DictionaryTermEntry ReadTermRecordV3(BinaryReader reader)
    {
        byte kind = reader.ReadByte();
        ValidateEntryKind(kind);

        string expression = reader.ReadString();
        string reading = reader.ReadString();
        uint posMask = reader.ReadUInt32();
        int score = reader.ReadInt32();
        int sequence = reader.ReadInt32();
        DictionaryEntryFlags flags = (DictionaryEntryFlags)reader.ReadByte();

        if (kind == RedirectEntryKind)
        {
            string[] targets = ReadStrings(reader);
            string[] reasons = ReadStrings(reader);
            return new DictionaryTermEntry(
                expression, reading, Array.Empty<string>(), Array.Empty<string>(), posMask, score,
                targets, reasons, Array.Empty<string>(), Array.Empty<string>(), sequence, flags);
        }

        string[] defTags = ReadStrings(reader);
        string[] termTags = ReadStrings(reader);
        string[] glosses = ReadStrings(reader);
        string[] mergedTags = MergeTagArrays(defTags, termTags);
        return new DictionaryTermEntry(
            expression, reading, glosses, mergedTags, posMask, score,
            null, null, defTags, termTags, sequence, flags);
    }

    private static void ValidateEntryKind(byte kind)
    {
        if (kind != TermEntryKind && kind != RedirectEntryKind)
            throw new InvalidDataException($"Unknown term entry kind {kind}.");
    }

    private static string[] MergeTagArrays(string[] defTags, string[] termTags)
    {
        if (termTags.Length == 0)
            return defTags;
        if (defTags.Length == 0)
            return termTags;

        var merged = new List<string>(defTags.Length + termTags.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string tag in defTags)
        {
            if (seen.Add(tag)) merged.Add(tag);
        }

        foreach (string tag in termTags)
        {
            if (seen.Add(tag)) merged.Add(tag);
        }

        return merged.ToArray();
    }

    internal static void WriteStrings(BinaryWriter writer, IReadOnlyList<string> values)
    {
        writer.Write(values.Count);
        for (int i = 0; i < values.Count; i++) writer.Write(values[i]);
    }

    internal static string[] ReadStrings(BinaryReader reader)
    {
        int count = ReadCount(reader, MinStringBytes);
        if (count > MaxStringArrayLength)
            throw new InvalidDataException($"String array length {count} exceeds {MaxStringArrayLength}.");

        var values = new string[count];
        for (int i = 0; i < count; i++) values[i] = reader.ReadString();
        return values;
    }

    internal static void WriteNullableInt(BinaryWriter writer, int? value)
    {
        writer.Write(value.HasValue);
        writer.Write(value.GetValueOrDefault());
    }

    internal static int? ReadNullableInt(BinaryReader reader)
    {
        bool hasValue = reader.ReadBoolean();
        int value = reader.ReadInt32();
        return hasValue ? value : null;
    }

    // Rejects counts the remaining bytes cannot hold so corrupt files never drive huge allocations.
    internal static int ReadCount(BinaryReader reader, int minRecordBytes)
    {
        int count = reader.ReadInt32();
        long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        if (count < 0 || count > remaining / minRecordBytes)
            throw new InvalidDataException($"Count {count} exceeds remaining {remaining} bytes.");

        return count;
    }
}
