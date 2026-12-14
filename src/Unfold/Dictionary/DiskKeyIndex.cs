using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Unfold.Dictionary;

internal sealed class DiskKeyIndexReader : IDisposable
{
    private const int StackKeyBytes = 256;
    private const int StackPostingCount = 16;
    private const int FenceFixedBytes = sizeof(long) + sizeof(int) + sizeof(ushort);
    private const int KeyRecordTailBytes = sizeof(int) + sizeof(int);

    private readonly SafeFileHandle _keys;
    private readonly SafeFileHandle _postings;
    private readonly int _postingBytes;
    private readonly long _postingRecordCount;
    private readonly byte[] _fenceKeyBytes;
    private readonly int[] _fenceKeyOffsets;
    private readonly ushort[] _fenceKeyLengths;
    private readonly long[] _blockOffsets;
    private readonly int[] _blockLengths;
    private readonly byte[] _bloom;
    private readonly object _gate = new();
    private bool _disposed;

    private DiskKeyIndexReader(
        SafeFileHandle keys,
        SafeFileHandle postings,
        int formatVersion,
        long postingRecordCount,
        FenceTable fences,
        byte[] bloom)
    {
        _keys = keys;
        _postings = postings;
        FormatVersion = formatVersion;
        _postingBytes = DiskKeyIndexFormat.GetPostingByteSize(formatVersion);
        _postingRecordCount = postingRecordCount;
        _fenceKeyBytes = fences.KeyBytes;
        _fenceKeyOffsets = fences.KeyOffsets;
        _fenceKeyLengths = fences.KeyLengths;
        _blockOffsets = fences.BlockOffsets;
        _blockLengths = fences.BlockLengths;
        _bloom = bloom;
    }

    public int FormatVersion { get; }

    public static DiskKeyIndexReader? TryOpen(string packDirectory)
    {
        string keysPath = Path.Combine(packDirectory, CompiledPackFormat.KeysFileName);
        if (!File.Exists(keysPath))
        {
            return null;
        }

        string postingsPath = Path.Combine(packDirectory, DiskKeyIndexFormat.PostingsFileName);
        SafeFileHandle? keys = null;
        SafeFileHandle? postings = null;
        try
        {
            keys = File.OpenHandle(keysPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
            // Validate keys.bin first so a v1 pack (no postings.bin) fails as InvalidDataException and can migrate.
            KeysHeader header = ReadKeysHeader(keys);

            postings = File.OpenHandle(postingsPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
            long postingRecordCount = ReadPostingsHeader(postings, header.Version);
            FenceTable fences = ReadFences(keys, header);

            byte[] bloom = new byte[header.BloomByteLength];
            ReadExactly(keys, bloom, header.BloomOffset);

            return new DiskKeyIndexReader(keys, postings, header.Version, postingRecordCount, fences, bloom);
        }
        catch
        {
            postings?.Dispose();
            keys?.Dispose();
            throw;
        }
    }

    public IReadOnlyList<DictionaryKeyPosting> FindPostings(string normalizedKey)
    {
        int byteCount = Encoding.UTF8.GetByteCount(normalizedKey);
        byte[]? rented = null;
        Span<byte> buffer = byteCount <= StackKeyBytes
            ? stackalloc byte[StackKeyBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            int written = Encoding.UTF8.GetBytes(normalizedKey, buffer);
            ReadOnlySpan<byte> key = buffer[..written];
            if (!DiskKeyIndexFormat.MayContain(_bloom, key))
            {
                return Array.Empty<DictionaryKeyPosting>();
            }

            int block = FindCandidateBlock(key);
            if (block < 0 || !TryAcquireHandles())
            {
                return Array.Empty<DictionaryKeyPosting>();
            }

            try
            {
                return ReadBlockPostings(block, key);
            }
            finally
            {
                _postings.DangerousRelease();
                _keys.DangerousRelease();
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            // SafeHandle defers the real close until in-flight probes release their references.
            _keys.Dispose();
            _postings.Dispose();
        }
    }

    // Reference counting lets probes read outside the lock while Dispose stays race-free.
    private bool TryAcquireHandles()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            bool keysAdded = false;
            bool postingsAdded = false;
            _keys.DangerousAddRef(ref keysAdded);
            _postings.DangerousAddRef(ref postingsAdded);
            return true;
        }
    }

    private int FindCandidateBlock(ReadOnlySpan<byte> key)
    {
        // Last block whose first key is <= key.
        int low = 0;
        int high = _blockOffsets.Length - 1;
        int candidate = -1;
        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            ReadOnlySpan<byte> fenceKey = _fenceKeyBytes.AsSpan(_fenceKeyOffsets[mid], _fenceKeyLengths[mid]);
            int cmp = fenceKey.SequenceCompareTo(key);
            if (cmp == 0)
            {
                return mid;
            }

            if (cmp < 0)
            {
                candidate = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return candidate;
    }

    private DictionaryKeyPosting[] ReadBlockPostings(int block, ReadOnlySpan<byte> key)
    {
        int blockLength = _blockLengths[block];
        byte[] rented = ArrayPool<byte>.Shared.Rent(blockLength);
        try
        {
            Span<byte> data = rented.AsSpan(0, blockLength);
            ReadExactly(_keys, data, _blockOffsets[block]);

            int position = 0;
            while (position < blockLength)
            {
                if (blockLength - position < sizeof(ushort))
                {
                    throw Corrupt("truncated key record");
                }

                int keyLength = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
                position += sizeof(ushort);
                if (blockLength - position < keyLength + KeyRecordTailBytes)
                {
                    throw Corrupt("truncated key record");
                }

                int cmp = data.Slice(position, keyLength).SequenceCompareTo(key);
                position += keyLength;
                if (cmp > 0)
                {
                    break;
                }

                if (cmp == 0)
                {
                    int start = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
                    int count = BinaryPrimitives.ReadInt32LittleEndian(data[(position + sizeof(int))..]);
                    return ReadPostings(start, count);
                }

                position += KeyRecordTailBytes;
            }

            return Array.Empty<DictionaryKeyPosting>();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private DictionaryKeyPosting[] ReadPostings(int start, int count)
    {
        if (start < 0 || count <= 0 || (long)start + count > _postingRecordCount)
        {
            throw Corrupt("posting range outside postings.bin");
        }

        int byteLength = count * _postingBytes;
        long offset = DiskKeyIndexFormat.PostingsHeaderBytes + (long)start * _postingBytes;
        byte[]? rented = null;
        Span<byte> data = count <= StackPostingCount
            ? stackalloc byte[StackPostingCount * DiskKeyIndexFormat.PostingBytesV3]
            : (rented = ArrayPool<byte>.Shared.Rent(byteLength));
        try
        {
            data = data[..byteLength];
            ReadExactly(_postings, data, offset);

            var result = new DictionaryKeyPosting[count];
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> record = data.Slice(i * _postingBytes, _postingBytes);
                result[i] = DiskKeyIndexFormat.ReadPosting(record, FormatVersion);
            }

            return result;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static long ReadPostingsHeader(SafeFileHandle postings, int expectedVersion)
    {
        long length = RandomAccess.GetLength(postings);
        if (length < DiskKeyIndexFormat.PostingsHeaderBytes)
        {
            throw Corrupt("postings.bin header truncated");
        }

        Span<byte> header = stackalloc byte[DiskKeyIndexFormat.PostingsHeaderBytes];
        ReadExactly(postings, header, 0);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != DiskKeyIndexFormat.MagicPostings)
        {
            throw Corrupt("postings.bin magic mismatch");
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(header[sizeof(uint)..]);
        if (version != expectedVersion)
        {
            throw Corrupt("postings.bin version mismatch");
        }

        int postingBytes = DiskKeyIndexFormat.GetPostingByteSize(version);
        return (length - DiskKeyIndexFormat.PostingsHeaderBytes) / postingBytes;
    }

    private static KeysHeader ReadKeysHeader(SafeFileHandle keys)
    {
        long length = RandomAccess.GetLength(keys);
        if (length < DiskKeyIndexFormat.KeysHeaderBytes)
        {
            throw Corrupt("keys.bin header truncated");
        }

        Span<byte> data = stackalloc byte[DiskKeyIndexFormat.KeysHeaderBytes];
        ReadExactly(keys, data, 0);
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != DiskKeyIndexFormat.MagicKeys)
        {
            throw Corrupt("keys.bin magic mismatch");
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (!DiskKeyIndexFormat.IsSupportedVersion(version))
        {
            throw Corrupt("keys.bin version mismatch");
        }

        var header = new KeysHeader(
            Version: version,
            UniqueKeyCount: BinaryPrimitives.ReadInt32LittleEndian(data[8..]),
            BlockCount: BinaryPrimitives.ReadInt32LittleEndian(data[12..]),
            FenceOffset: BinaryPrimitives.ReadInt64LittleEndian(data[16..]),
            BloomOffset: BinaryPrimitives.ReadInt64LittleEndian(data[24..]),
            BloomByteLength: BinaryPrimitives.ReadInt32LittleEndian(data[32..]));

        if (header.UniqueKeyCount < 0 || header.BlockCount < 0
            || header.BlockCount > header.UniqueKeyCount
            || (long)header.BlockCount * DiskKeyIndexFormat.BlockSize < header.UniqueKeyCount)
        {
            throw Corrupt("keys.bin counts invalid");
        }

        if (header.FenceOffset < DiskKeyIndexFormat.KeysHeaderBytes
            || header.BloomOffset < header.FenceOffset
            || header.BloomOffset - header.FenceOffset > int.MaxValue
            || header.BloomByteLength != DiskKeyIndexFormat.ComputeBloomByteLength(header.UniqueKeyCount)
            || header.BloomOffset + header.BloomByteLength > length)
        {
            throw Corrupt("keys.bin section offsets invalid");
        }

        return header;
    }

    private static FenceTable ReadFences(SafeFileHandle keys, KeysHeader header)
    {
        int fenceLength = (int)(header.BloomOffset - header.FenceOffset);
        int blockCount = header.BlockCount;
        long fixedBytes = (long)blockCount * FenceFixedBytes;
        if (fixedBytes > fenceLength)
        {
            throw Corrupt("fence section truncated");
        }

        byte[] data = new byte[fenceLength];
        ReadExactly(keys, data, header.FenceOffset);

        var table = new FenceTable(
            KeyBytes: new byte[fenceLength - fixedBytes],
            KeyOffsets: new int[blockCount],
            KeyLengths: new ushort[blockCount],
            BlockOffsets: new long[blockCount],
            BlockLengths: new int[blockCount]);

        int position = 0;
        int keyCursor = 0;
        long expectedBlockOffset = DiskKeyIndexFormat.KeysHeaderBytes;
        for (int i = 0; i < blockCount; i++)
        {
            if (fenceLength - position < FenceFixedBytes)
            {
                throw Corrupt("fence record truncated");
            }

            long blockOffset = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(position));
            int blockLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(position + sizeof(long)));
            ushort keyLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(position + sizeof(long) + sizeof(int)));
            position += FenceFixedBytes;

            // Blocks are written back to back, so each must start where the previous ended.
            if (blockOffset != expectedBlockOffset || blockLength <= 0
                || blockOffset + blockLength > header.FenceOffset
                || fenceLength - position < keyLength)
            {
                throw Corrupt("fence record out of range");
            }

            ReadOnlySpan<byte> firstKey = data.AsSpan(position, keyLength);
            if (i > 0 && table.KeyBytes.AsSpan(table.KeyOffsets[i - 1], table.KeyLengths[i - 1]).SequenceCompareTo(firstKey) >= 0)
            {
                throw Corrupt("fence keys not strictly ascending");
            }

            firstKey.CopyTo(table.KeyBytes.AsSpan(keyCursor));
            table.KeyOffsets[i] = keyCursor;
            table.KeyLengths[i] = keyLength;
            table.BlockOffsets[i] = blockOffset;
            table.BlockLengths[i] = blockLength;
            keyCursor += keyLength;
            position += keyLength;
            expectedBlockOffset = blockOffset + blockLength;
        }

        if (position != fenceLength || expectedBlockOffset != header.FenceOffset)
        {
            throw Corrupt("fence section size mismatch");
        }

        return table;
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            int read = RandomAccess.Read(handle, buffer, offset);
            if (read == 0)
            {
                throw Corrupt("unexpected end of file");
            }

            buffer = buffer[read..];
            offset += read;
        }
    }

    private static InvalidDataException Corrupt(string detail) =>
        new($"Dictionary key index is corrupt: {detail}.");

    private readonly record struct KeysHeader(
        int Version,
        int UniqueKeyCount,
        int BlockCount,
        long FenceOffset,
        long BloomOffset,
        int BloomByteLength);

    private readonly record struct FenceTable(
        byte[] KeyBytes,
        int[] KeyOffsets,
        ushort[] KeyLengths,
        long[] BlockOffsets,
        int[] BlockLengths);
}
