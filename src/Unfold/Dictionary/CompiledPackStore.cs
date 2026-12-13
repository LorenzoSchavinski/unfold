using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Unfold.Dictionary;

internal sealed class CompiledPackWriter : IDisposable
{
    private readonly string _packDirectory;
    private readonly BinaryWriter _entries;
    private readonly DiskKeyIndexBuilder _keyBuilder;
    private readonly Dictionary<string, DictionaryKanjiEntry> _kanji = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entryKeys = new(StringComparer.Ordinal);
    private int _termCount;
    private bool _entriesClosed;

    public CompiledPackWriter(string packDirectory)
    {
        _packDirectory = packDirectory;
        Directory.CreateDirectory(packDirectory);
        _entries = CreateFile(CompiledPackFormat.EntriesFileName);
        CompiledPackFormat.WriteHeader(_entries, CompiledPackFormat.EntriesMagic, CompiledPackFormat.EntriesFormatVersionV3);
        _keyBuilder = new DiskKeyIndexBuilder(packDirectory);
    }

    public void AddTerm(DictionaryTermEntry entry)
    {
        long offset = _entries.BaseStream.Position;
        CompiledPackFormat.WriteTermRecordV3(_entries, entry);
        _termCount++;

        string expressionKey = DictionaryTextNormalizer.NormalizeKey(entry.Expression);
        string readingKey = DictionaryTextNormalizer.NormalizeKey(entry.Reading);
        _entryKeys.Clear();
        _entryKeys.Add(expressionKey);
        _entryKeys.Add(DictionaryTextNormalizer.KatakanaToHiragana(expressionKey));
        _entryKeys.Add(readingKey);
        _entryKeys.Add(DictionaryTextNormalizer.KatakanaToHiragana(readingKey));

        var posting = new DictionaryKeyPosting(offset, entry.PosMask, entry.Score, entry.Sequence, entry.Flags);
        foreach (string key in _entryKeys)
        {
            if (key.Length > 0) _keyBuilder.Add(key, posting);
        }
    }

    public void AddKanji(DictionaryKanjiEntry entry)
    {
        if (!_kanji.TryGetValue(entry.Character, out var existing))
        {
            _kanji.Add(entry.Character, entry);
            return;
        }

        _kanji[entry.Character] = new DictionaryKanjiEntry(
            existing.Character,
            MergeDistinct(existing.Onyomi, entry.Onyomi),
            MergeDistinct(existing.Kunyomi, entry.Kunyomi),
            MergeDistinct(existing.Meanings, entry.Meanings),
            MergeDistinct(existing.Tags, entry.Tags),
            existing.Strokes ?? entry.Strokes,
            existing.Grade ?? entry.Grade,
            existing.Frequency ?? entry.Frequency);
    }

    public void WriteTagBank(IReadOnlyDictionary<string, DictionaryTagInfo> tagBank)
    {
        YomitanTagBank.WriteTagsFile(Path.Combine(_packDirectory, CompiledPackFormat.TagsFileName), tagBank);
    }

    public (int TermCount, int KanjiCount, int KeyCount) Complete()
    {
        CloseEntries();
        int keyCount = 0;
        if (_termCount == 0)
            File.Delete(Path.Combine(_packDirectory, CompiledPackFormat.EntriesFileName));
        else
            keyCount = _keyBuilder.Complete(
                Path.Combine(_packDirectory, CompiledPackFormat.KeysFileName),
                Path.Combine(_packDirectory, DiskKeyIndexFormat.PostingsFileName));

        if (_kanji.Count > 0) WriteKanji();
        return (_termCount, _kanji.Count, keyCount);
    }

    public void Dispose()
    {
        CloseEntries();
        _keyBuilder.Dispose();
    }

    private void CloseEntries()
    {
        if (_entriesClosed) return;
        _entriesClosed = true;
        _entries.Dispose();
    }

    private void WriteKanji()
    {
        using BinaryWriter writer = CreateFile(CompiledPackFormat.KanjiFileName);
        CompiledPackFormat.WriteHeader(writer, CompiledPackFormat.KanjiMagic);
        writer.Write(_kanji.Count);
        foreach (DictionaryKanjiEntry entry in _kanji.Values)
        {
            writer.Write(entry.Character);
            CompiledPackFormat.WriteStrings(writer, entry.Onyomi);
            CompiledPackFormat.WriteStrings(writer, entry.Kunyomi);
            CompiledPackFormat.WriteStrings(writer, entry.Meanings);
            CompiledPackFormat.WriteStrings(writer, entry.Tags);
            CompiledPackFormat.WriteNullableInt(writer, entry.Strokes);
            CompiledPackFormat.WriteNullableInt(writer, entry.Grade);
            CompiledPackFormat.WriteNullableInt(writer, entry.Frequency);
        }
    }

    private BinaryWriter CreateFile(string fileName) =>
        new(new FileStream(Path.Combine(_packDirectory, fileName), FileMode.Create, FileAccess.Write, FileShare.None), Encoding.UTF8);

    private static string[] MergeDistinct(string[] first, string[] second) =>
        first.Concat(second).Distinct(StringComparer.Ordinal).ToArray();
}

public sealed class CompiledPackReader : IDisposable
{
    // Smallest on-disk kanji record size, used to bound counts read from kanji.bin.
    private const int MinKanjiRecordBytes = 1 + (4 * sizeof(int)) + (3 * (sizeof(bool) + sizeof(int)));

    private static readonly IReadOnlyDictionary<string, DictionaryTagInfo> EmptyTagMetadata =
        new Dictionary<string, DictionaryTagInfo>(0, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> EmptyTagLabels =
        new Dictionary<string, string>(0, StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();
    private DiskKeyIndexReader? _keyIndex;
    private bool _keyIndexLoaded;
    private Dictionary<string, DictionaryKanjiEntry>? _kanji;
    private Dictionary<string, DictionaryTagInfo>? _tagMetadata;
    private Dictionary<string, string>? _tagLabels;
    private bool _tagsLoaded;
    private BinaryReader? _entries;
    private int _entriesVersion;
    private int _indexVersion;
    private bool _indexVersionLoaded;
    private bool _entriesFailed;
    private bool _disposed;

    public CompiledPackReader(string packDirectory, DictionaryPackManifest manifest)
    {
        PackDirectory = packDirectory;
        Manifest = manifest;
    }

    public DictionaryPackManifest Manifest { get; }

    public string PackDirectory { get; }

    public IReadOnlyDictionary<string, DictionaryTagInfo> TagMetadata
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) return EmptyTagMetadata;
                EnsureTagsLoadedLocked();
                return _tagMetadata ?? EmptyTagMetadata;
            }
        }
    }

    public IReadOnlyDictionary<string, string> TagLabels
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) return EmptyTagLabels;
                EnsureTagsLoadedLocked();
                return _tagLabels ?? EmptyTagLabels;
            }
        }
    }

    public int EntriesFormatVersion
    {
        get
        {
            lock (_sync)
            {
                if (_entriesVersion > 0 || _disposed) return _entriesVersion;
                CompiledPackFormat.TryReadHeaderVersion(
                    Path.Combine(PackDirectory, CompiledPackFormat.EntriesFileName),
                    CompiledPackFormat.EntriesMagic,
                    out _entriesVersion);
                return _entriesVersion;
            }
        }
    }

    public int IndexFormatVersion
    {
        get
        {
            lock (_sync)
            {
                if (_indexVersionLoaded || _disposed) return _indexVersion;
                _indexVersionLoaded = true;
                CompiledPackFormat.TryReadHeaderVersion(
                    Path.Combine(PackDirectory, CompiledPackFormat.KeysFileName),
                    CompiledPackFormat.KeysMagic,
                    out _indexVersion);
                return _indexVersion;
            }
        }
    }

    public static void ReadFormatHeaders(string packDir, out int entriesVersion, out int indexVersion)
    {
        CompiledPackFormat.TryReadHeaderVersion(
            Path.Combine(packDir, CompiledPackFormat.EntriesFileName),
            CompiledPackFormat.EntriesMagic,
            out entriesVersion);
        CompiledPackFormat.TryReadHeaderVersion(
            Path.Combine(packDir, CompiledPackFormat.KeysFileName),
            CompiledPackFormat.KeysMagic,
            out indexVersion);
    }

    public IReadOnlyList<DictionaryKeyPosting> FindPostings(string normalizedKey)
    {
        lock (_sync)
        {
            if (_disposed) return Array.Empty<DictionaryKeyPosting>();

            if (!_keyIndexLoaded)
            {
                _keyIndexLoaded = true;
                try { _keyIndex = OpenKeyIndex(); }
                catch (Exception ex) when (IsCorruptData(ex))
                {
                    // Leave null so a corrupt keys.bin is not reopened on every hover; Unload retries.
                    _keyIndex = null;
                }
            }

            if (_keyIndex is null) return Array.Empty<DictionaryKeyPosting>();

            try { return _keyIndex.FindPostings(normalizedKey); }
            catch (Exception ex) when (IsCorruptData(ex))
            {
                // One corrupt block should miss this key only, not break lookups across other packs.
                return Array.Empty<DictionaryKeyPosting>();
            }
        }
    }

    public DictionaryTermEntry? ReadTermEntry(long offset)
    {
        lock (_sync)
        {
            if (_disposed || _entriesFailed) return null;

            if (_entries is null)
            {
                string path = Path.Combine(PackDirectory, CompiledPackFormat.EntriesFileName);
                if (!File.Exists(path)) return null;

                try { (_entries, _entriesVersion) = OpenEntries(path); }
                catch (Exception ex) when (IsCorruptData(ex))
                {
                    // A bad header fails every read, so stop reopening until Unload.
                    _entriesFailed = true;
                    return null;
                }
            }

            Stream stream = _entries.BaseStream;
            if (offset < CompiledPackFormat.HeaderSize || offset >= stream.Length) return null;

            try
            {
                stream.Seek(offset, SeekOrigin.Begin);
                IReadOnlyDictionary<string, DictionaryTagInfo>? tagBank = null;
                if (_entriesVersion < CompiledPackFormat.EntriesFormatVersionV3)
                {
                    EnsureTagsLoadedLocked();
                    tagBank = _tagMetadata;
                }

                return CompiledPackFormat.ReadTermRecord(_entries, _entriesVersion, tagBank);
            }
            catch (Exception ex) when (IsCorruptData(ex))
            {
                // One bad record should not disable the whole file; other offsets may still decode.
                return null;
            }
        }
    }

    public DictionaryKanjiEntry? FindKanji(string character)
    {
        lock (_sync)
        {
            if (_disposed) return null;

            if (_kanji is null)
            {
                try { _kanji = LoadKanji(); }
                catch (Exception ex) when (IsCorruptData(ex))
                {
                    // Cache empty table so a corrupt kanji.bin is not reparsed on every hover; Unload retries.
                    _kanji = new Dictionary<string, DictionaryKanjiEntry>(StringComparer.Ordinal);
                }
            }

            return _kanji.TryGetValue(character, out var entry) ? entry : null;
        }
    }

    public string ResolveTag(string tag)
    {
        if (string.IsNullOrEmpty(tag)) return tag;

        lock (_sync)
        {
            if (_disposed) return tag;
            EnsureTagsLoadedLocked();
            return _tagLabels is not null && _tagLabels.TryGetValue(tag, out string? label) ? label : tag;
        }
    }

    public void Unload()
    {
        lock (_sync)
        {
            _keyIndex?.Dispose();
            _keyIndex = null;
            _keyIndexLoaded = false;
            _kanji = null;
            _tagMetadata = null;
            _tagLabels = null;
            _tagsLoaded = false;
            _entries?.Dispose();
            _entries = null;
            _entriesVersion = 0;
            _indexVersion = 0;
            _indexVersionLoaded = false;
            _entriesFailed = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            Unload();
        }
    }

    private void EnsureTagsLoadedLocked()
    {
        if (_tagsLoaded) return;
        _tagsLoaded = true;
        _tagMetadata = YomitanTagBank.ReadTagsFile(Path.Combine(PackDirectory, CompiledPackFormat.TagsFileName));
        _tagLabels = _tagMetadata is not null ? YomitanTagBank.BuildTagLabels(_tagMetadata) : null;
    }

    private static (BinaryReader Reader, int Version) OpenEntries(string path)
    {
        BinaryReader reader = OpenForRead(path);
        try
        {
            int version = CompiledPackFormat.ReadHeader(
                reader,
                CompiledPackFormat.EntriesMagic,
                CompiledPackFormat.EntriesFileName,
                CompiledPackFormat.EntriesFormatVersionV3);
            return (reader, version);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private DiskKeyIndexReader? OpenKeyIndex()
    {
        try { return DiskKeyIndexReader.TryOpen(PackDirectory); }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
        {
            // Packs installed before v2 hold a v1 keys.bin and no postings.bin; upgrade in place instead of re-downloading.
            if (!DiskKeyIndexMigrator.TryMigrateV1Keys(PackDirectory)) throw;
        }

        return DiskKeyIndexReader.TryOpen(PackDirectory);
    }

    private Dictionary<string, DictionaryKanjiEntry> LoadKanji()
    {
        string path = Path.Combine(PackDirectory, CompiledPackFormat.KanjiFileName);
        if (!File.Exists(path)) return new Dictionary<string, DictionaryKanjiEntry>(StringComparer.Ordinal);

        using var reader = OpenForRead(path);
        CompiledPackFormat.ReadHeader(reader, CompiledPackFormat.KanjiMagic, CompiledPackFormat.KanjiFileName);
        int count = CompiledPackFormat.ReadCount(reader, MinKanjiRecordBytes);
        var kanji = new Dictionary<string, DictionaryKanjiEntry>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string character = reader.ReadString();
            kanji[character] = new DictionaryKanjiEntry(
                character,
                CompiledPackFormat.ReadStrings(reader),
                CompiledPackFormat.ReadStrings(reader),
                CompiledPackFormat.ReadStrings(reader),
                CompiledPackFormat.ReadStrings(reader),
                CompiledPackFormat.ReadNullableInt(reader),
                CompiledPackFormat.ReadNullableInt(reader),
                CompiledPackFormat.ReadNullableInt(reader));
        }

        return kanji;
    }

    private static BinaryReader OpenForRead(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), Encoding.UTF8);

    // EndOfStreamException is an IOException; FormatException comes from a corrupt string length prefix.
    private static bool IsCorruptData(Exception exception) =>
        exception is IOException or InvalidDataException or FormatException;
}
