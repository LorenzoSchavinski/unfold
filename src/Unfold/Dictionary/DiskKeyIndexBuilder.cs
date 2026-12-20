using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Unfold.Dictionary;

// Builds keys.bin/postings.bin v3 with an external merge sort so peak RAM stays bounded for multi-million-key packs.
internal sealed class DiskKeyIndexBuilder : IDisposable
{
    public const int SpillThreshold = 200_000;
    private const int MaxKeyBytes = 4096;
    private const int MaxChunkKeyBytes = 8 * 1024 * 1024;
    private const int InitialChunkKeyBytes = 64 * 1024;
    private const int InitialChunkRecords = 4096;
    internal const int FileBufferBytes = 64 * 1024;
    internal const string RunDirectoryPrefix = ".keyruns-";
    // Small per-run buffer because a merge keeps every run open at once.
    private const int RunReadBufferBytes = 16 * 1024;
    private const string RunFilePattern = "keyrun-*.tmp";

    private readonly HashSet<string> _entryKeys = new(StringComparer.Ordinal);
    private readonly string _runDirectory;
    private byte[] _keyBytes = new byte[InitialChunkKeyBytes];
    private ChunkRecord[] _records = new ChunkRecord[InitialChunkRecords];
    private int _keyBytesUsed;
    private int _recordCount;
    private int _runCount;

    public DiskKeyIndexBuilder(string workingDirectory)
    {
        _runDirectory = Path.Combine(workingDirectory, $"{RunDirectoryPrefix}{Guid.NewGuid():N}");
    }

    internal DictionaryKeyPosting AddTerm(DictionaryTermEntry entry, long offset)
    {
        _entryKeys.Clear();
        AddForms(entry.Expression);
        AddForms(entry.Reading);
        var posting = new DictionaryKeyPosting(offset, entry.PosMask, entry.Score, entry.Sequence, entry.Flags);
        foreach (string key in _entryKeys) Add(key, posting);
        return posting;

        void AddForms(string text)
        {
            string key = DictionaryTextNormalizer.NormalizeKey(text);
            _entryKeys.Add(key);
            _entryKeys.Add(DictionaryTextNormalizer.KatakanaToHiragana(key));
        }
    }

    internal int Complete(string directory) => Complete(
        Path.Combine(directory, CompiledPackFormat.KeysFileName),
        Path.Combine(directory, DiskKeyIndexFormat.PostingsFileName));

    public void Add(string normalizedKey, DictionaryKeyPosting posting)
    {
        // Every char encodes to at least one UTF-8 byte, so longer strings can never fit.
        if (normalizedKey.Length == 0 || normalizedKey.Length > MaxKeyBytes)
        {
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(normalizedKey.Length);
        if (_keyBytesUsed + maxBytes > MaxChunkKeyBytes)
        {
            SpillChunk();
        }

        EnsureKeyCapacity(_keyBytesUsed + maxBytes);
        int keyLength = Encoding.UTF8.GetBytes(normalizedKey.AsSpan(), _keyBytes.AsSpan(_keyBytesUsed));
        if (keyLength > MaxKeyBytes)
        {
            return;
        }

        if (_recordCount == _records.Length)
        {
            Array.Resize(ref _records, Math.Min(Math.Max(_records.Length * 2, InitialChunkRecords), SpillThreshold));
        }

        _records[_recordCount++] = new ChunkRecord(_keyBytesUsed, (ushort)keyLength, posting);
        _keyBytesUsed += keyLength;
        if (_recordCount == SpillThreshold)
        {
            SpillChunk();
        }
    }

    public int Complete(string keysPath, string postingsPath)
    {
        try
        {
            using IndexWriter writer = new IndexWriter(keysPath, postingsPath);
            if (_runCount == 0)
            {
                SortChunk();
                foreach (ChunkRecord record in _records.AsSpan(0, _recordCount))
                {
                    writer.Add(_keyBytes.AsSpan(record.KeyOffset, record.KeyLength), record.Posting);
                }
            }
            else
            {
                SpillChunk();
                // The chunk is no longer needed; free it so merge buffers do not stack on top of it.
                _keyBytes = Array.Empty<byte>();
                _records = Array.Empty<ChunkRecord>();
                MergeRuns(writer);
            }

            return writer.Finish();
        }
        finally
        {
            DeleteRuns();
        }
    }

    public void Dispose()
    {
        DeleteRuns();
    }

    private void EnsureKeyCapacity(int requiredBytes)
    {
        if (requiredBytes <= _keyBytes.Length)
        {
            return;
        }

        int size = Math.Max(_keyBytes.Length, InitialChunkKeyBytes);
        while (size < requiredBytes)
        {
            size *= 2;
        }

        Array.Resize(ref _keyBytes, Math.Min(size, MaxChunkKeyBytes));
    }

    private void SortChunk()
    {
        _records.AsSpan(0, _recordCount).Sort(new ChunkComparer(_keyBytes));
    }

    private void SpillChunk()
    {
        if (_recordCount == 0)
        {
            return;
        }

        SortChunk();
        Directory.CreateDirectory(_runDirectory);
        FileStream stream = new FileStream(RunPath(_runCount), FileMode.CreateNew, FileAccess.Write, FileShare.None, FileBufferBytes);
        using (BinaryWriter writer = new BinaryWriter(stream))
        {
            foreach (ChunkRecord record in _records.AsSpan(0, _recordCount))
            {
                writer.Write(record.KeyLength);
                writer.Write(_keyBytes.AsSpan(record.KeyOffset, record.KeyLength));
                DiskKeyIndexFormat.WritePostingV3(writer, record.Posting);
            }
        }

        _runCount++;
        _recordCount = 0;
        _keyBytesUsed = 0;
    }

    private void MergeRuns(IndexWriter writer)
    {
        RunReader?[] readers = new RunReader?[_runCount];
        try
        {
            PriorityQueue<RunReader, RunReader> queue = new PriorityQueue<RunReader, RunReader>(_runCount, RunReaderComparer.Instance);
            for (int i = 0; i < _runCount; i++)
            {
                RunReader reader = new RunReader(RunPath(i));
                readers[i] = reader;
                if (reader.MoveNext())
                {
                    queue.Enqueue(reader, reader);
                }
            }

            // A reader is only mutated after it leaves the queue, so using it as its own priority is safe.
            while (queue.TryDequeue(out RunReader? reader, out _))
            {
                writer.Add(reader.Key, reader.Posting);
                if (reader.MoveNext())
                {
                    queue.Enqueue(reader, reader);
                }
            }
        }
        finally
        {
            foreach (RunReader? reader in readers)
            {
                reader?.Dispose();
            }
        }
    }

    private string RunPath(int runIndex)
    {
        return Path.Combine(_runDirectory, $"keyrun-{runIndex}.tmp");
    }

    private void DeleteRuns()
    {
        _runCount = 0;
        if (!Directory.Exists(_runDirectory))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(_runDirectory, RunFilePattern))
        {
            File.Delete(path);
        }

        Directory.Delete(_runDirectory);
    }

    internal static BinaryReader OpenSequentialRead(string path, int bufferBytes)
    {
        FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferBytes, FileOptions.SequentialScan);
        return new BinaryReader(stream, Encoding.UTF8);
    }

    private readonly record struct ChunkRecord(int KeyOffset, ushort KeyLength, DictionaryKeyPosting Posting);

    private readonly struct ChunkComparer : IComparer<ChunkRecord>
    {
        private readonly byte[] _keyBytes;

        public ChunkComparer(byte[] keyBytes)
        {
            _keyBytes = keyBytes;
        }

        public int Compare(ChunkRecord x, ChunkRecord y)
        {
            int order = _keyBytes.AsSpan(x.KeyOffset, x.KeyLength).SequenceCompareTo(_keyBytes.AsSpan(y.KeyOffset, y.KeyLength));
            return order != 0 ? order : x.Posting.EntryOffset.CompareTo(y.Posting.EntryOffset);
        }
    }

    private sealed class RunReaderComparer : IComparer<RunReader>
    {
        public static readonly RunReaderComparer Instance = new RunReaderComparer();

        public int Compare(RunReader? x, RunReader? y)
        {
            int order = x!.Key.SequenceCompareTo(y!.Key);
            return order != 0 ? order : x.Posting.EntryOffset.CompareTo(y.Posting.EntryOffset);
        }
    }

    private sealed class RunReader : IDisposable
    {
        private readonly BinaryReader _reader;
        private readonly long _length;
        private readonly byte[] _key = new byte[MaxKeyBytes];
        private int _keyLength;

        public RunReader(string path)
        {
            _reader = OpenSequentialRead(path, RunReadBufferBytes);
            _length = _reader.BaseStream.Length;
        }

        public ReadOnlySpan<byte> Key => _key.AsSpan(0, _keyLength);

        public DictionaryKeyPosting Posting { get; private set; }

        public bool MoveNext()
        {
            Stream stream = _reader.BaseStream;
            if (stream.Position == _length)
            {
                return false;
            }

            _keyLength = _reader.ReadUInt16();
            stream.ReadExactly(_key, 0, _keyLength);
            Posting = DiskKeyIndexFormat.ReadPostingV3(_reader);
            return true;
        }

        public void Dispose()
        {
            _reader.Dispose();
        }
    }

    // Groups the sorted (key, posting) stream into keys.bin blocks and sequential postings.bin records.
    private sealed class IndexWriter : IDisposable
    {
        private readonly FileStream _keysStream;
        private readonly BinaryWriter _keys;
        private readonly BinaryWriter _postings;
        private readonly MemoryStream _fenceBuffer = new MemoryStream();
        private readonly BinaryWriter _fences;
        private readonly byte[] _currentKey = new byte[MaxKeyBytes];
        private readonly byte[] _blockFirstKey = new byte[MaxKeyBytes];
        private bool _hasCurrentKey;
        private int _currentKeyLength;
        private int _currentPostingStart;
        private int _currentPostingCount;
        private long _lastEntryOffset;
        private int _postingCount;
        private int _uniqueKeyCount;
        private int _blockCount;
        private int _keysInBlock;
        private long _blockStart;
        private int _blockFirstKeyLength;

        public IndexWriter(string keysPath, string postingsPath)
        {
            // ReadWrite because the Bloom pass rereads the blocks just written.
            _keysStream = new FileStream(keysPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileBufferBytes);
            _keys = new BinaryWriter(_keysStream);
            try
            {
                _postings = new BinaryWriter(new FileStream(postingsPath, FileMode.Create, FileAccess.Write, FileShare.None, FileBufferBytes));
            }
            catch
            {
                _keys.Dispose();
                throw;
            }

            _fences = new BinaryWriter(_fenceBuffer);
            _postings.Write(DiskKeyIndexFormat.MagicPostings);
            _postings.Write(DiskKeyIndexFormat.KeysVersionV3);
            // The header needs counts and offsets known only at the end; Finish writes it over this gap.
            _keysStream.Position = DiskKeyIndexFormat.KeysHeaderBytes;
        }

        public void Add(ReadOnlySpan<byte> key, DictionaryKeyPosting posting)
        {
            if (_hasCurrentKey && key.SequenceEqual(_currentKey.AsSpan(0, _currentKeyLength)))
            {
                // Input is sorted by EntryOffset within a key, so duplicate postings are adjacent.
                if (posting.EntryOffset != _lastEntryOffset)
                {
                    AppendPosting(posting);
                }

                return;
            }

            if (_hasCurrentKey)
            {
                FlushKey();
            }

            key.CopyTo(_currentKey);
            _currentKeyLength = key.Length;
            _hasCurrentKey = true;
            _currentPostingStart = _postingCount;
            _currentPostingCount = 0;
            AppendPosting(posting);
        }

        public int Finish()
        {
            if (_hasCurrentKey)
            {
                FlushKey();
            }

            if (_keysInBlock > 0)
            {
                FlushBlock();
            }

            long fenceOffset = _keysStream.Position;
            _fenceBuffer.WriteTo(_keysStream);
            long bloomOffset = _keysStream.Position;
            byte[] bloom = BuildBloom();
            _keysStream.Position = bloomOffset;
            _keysStream.Write(bloom);

            _keysStream.Position = 0;
            _keys.Write(DiskKeyIndexFormat.MagicKeys);
            _keys.Write(DiskKeyIndexFormat.KeysVersionV3);
            _keys.Write(_uniqueKeyCount);
            _keys.Write(_blockCount);
            _keys.Write(fenceOffset);
            _keys.Write(bloomOffset);
            _keys.Write(bloom.Length);
            _keys.Flush();
            _postings.Flush();
            return _uniqueKeyCount;
        }

        public void Dispose()
        {
            // A flush failure on one writer must not leave the other file handle open.
            try
            {
                _keys.Dispose();
            }
            finally
            {
                try
                {
                    _postings.Dispose();
                }
                finally
                {
                    _fences.Dispose();
                }
            }
        }

        private void AppendPosting(DictionaryKeyPosting posting)
        {
            DiskKeyIndexFormat.WritePostingV3(_postings, posting);
            _postingCount = checked(_postingCount + 1);
            _currentPostingCount++;
            _lastEntryOffset = posting.EntryOffset;
        }

        private void FlushKey()
        {
            ReadOnlySpan<byte> key = _currentKey.AsSpan(0, _currentKeyLength);
            if (_keysInBlock == 0)
            {
                _blockStart = _keysStream.Position;
                key.CopyTo(_blockFirstKey);
                _blockFirstKeyLength = key.Length;
            }

            _keys.Write((ushort)key.Length);
            _keys.Write(key);
            _keys.Write(_currentPostingStart);
            _keys.Write(_currentPostingCount);
            _uniqueKeyCount++;
            _keysInBlock++;
            if (_keysInBlock == DiskKeyIndexFormat.BlockSize)
            {
                FlushBlock();
            }
        }

        private void FlushBlock()
        {
            _fences.Write(_blockStart);
            _fences.Write(checked((int)(_keysStream.Position - _blockStart)));
            _fences.Write((ushort)_blockFirstKeyLength);
            _fences.Write(_blockFirstKey.AsSpan(0, _blockFirstKeyLength));
            _blockCount++;
            _keysInBlock = 0;
        }

        // Bloom size depends on the final unique key count, so a sequential reread of the blocks fills it
        // instead of holding per-key hashes in memory.
        private byte[] BuildBloom()
        {
            byte[] bloom = new byte[DiskKeyIndexFormat.ComputeBloomByteLength(_uniqueKeyCount)];
            _keysStream.Position = DiskKeyIndexFormat.KeysHeaderBytes;
            using BinaryReader reader = new BinaryReader(_keysStream, Encoding.UTF8, leaveOpen: true);
            for (int i = 0; i < _uniqueKeyCount; i++)
            {
                int keyLength = reader.ReadUInt16();
                _keysStream.ReadExactly(_currentKey, 0, keyLength);
                DiskKeyIndexFormat.SetBloomBit(bloom, _currentKey.AsSpan(0, keyLength));
                _keysStream.Seek(sizeof(int) * 2, SeekOrigin.Current);
            }

            return bloom;
        }
    }
}
