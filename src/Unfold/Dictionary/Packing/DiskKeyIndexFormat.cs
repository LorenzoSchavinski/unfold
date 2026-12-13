using System;
using System.Buffers.Binary;
using System.IO;

namespace Unfold.Dictionary;

// keys.bin v2/v3 (little-endian):
//   header [0..36): uint magic, int version, int uniqueKeyCount, int blockCount,
//                   long fenceOffset, long bloomOffset, int bloomByteLength
//   blocks [36..fenceOffset): 1..BlockSize keys per block, sorted by unsigned UTF-8 byte order;
//                   record = ushort keyLen, byte[keyLen] key, int postingStartIndex, int postingCount
//   fences [fenceOffset..bloomOffset): per block = long blockOffset, int blockByteLen,
//                   ushort firstKeyLen, byte[firstKeyLen] firstKey
//   bloom  [bloomOffset..bloomOffset+bloomByteLength): raw bitset
// postings.bin v2: uint magic, int version (2), 16-byte records = long entryOffset, uint posMask, int score
// postings.bin v3: uint magic, int version (3), 21-byte records = long entryOffset, uint posMask, int score, int sequence, byte flags
internal static class DiskKeyIndexFormat
{
    public const string PostingsFileName = "postings.bin";
    public const uint MagicKeys = 0x4B444655;     // "UFDK"
    public const uint MagicPostings = 0x50444655; // "UFDP"
    public const int KeysVersionV2 = 2;
    public const int KeysVersionV3 = CompiledPackFormat.CurrentIndexVersion;
    public const int BlockSize = 64;
    public const int KeysHeaderBytes = 36;
    public const int PostingsHeaderBytes = 8;
    public const int PostingBytesV2 = 16;
    public const int PostingBytesV3 = 21;
    public const int BloomBitsPerKey = 10;
    public const int BloomProbeCount = 3;

    public static bool IsSupportedVersion(int version) => version is KeysVersionV2 or KeysVersionV3;

    public static int GetPostingByteSize(int version) => version == KeysVersionV3 ? PostingBytesV3 : PostingBytesV2;

    public static void WritePostingV3(BinaryWriter writer, DictionaryKeyPosting posting)
    {
        writer.Write(posting.EntryOffset);
        writer.Write(posting.PosMask);
        writer.Write(posting.Score);
        writer.Write(posting.Sequence);
        writer.Write((byte)posting.Flags);
    }

    public static DictionaryKeyPosting ReadPostingV2(BinaryReader reader) =>
        new(reader.ReadInt64(), reader.ReadUInt32(), reader.ReadInt32());

    public static DictionaryKeyPosting ReadPostingV3(BinaryReader reader) =>
        new(
            reader.ReadInt64(),
            reader.ReadUInt32(),
            reader.ReadInt32(),
            reader.ReadInt32(),
            (DictionaryEntryFlags)reader.ReadByte());

    public static DictionaryKeyPosting ReadPosting(ReadOnlySpan<byte> record, int version)
    {
        long entryOffset = BinaryPrimitives.ReadInt64LittleEndian(record);
        uint posMask = BinaryPrimitives.ReadUInt32LittleEndian(record[sizeof(long)..]);
        int score = BinaryPrimitives.ReadInt32LittleEndian(record[(sizeof(long) + sizeof(uint))..]);
        if (version != KeysVersionV3)
            return new DictionaryKeyPosting(entryOffset, posMask, score);

        int sequence = BinaryPrimitives.ReadInt32LittleEndian(record[(sizeof(long) + sizeof(uint) + sizeof(int))..]);
        var flags = (DictionaryEntryFlags)record[PostingBytesV3 - 1];
        return new DictionaryKeyPosting(entryOffset, posMask, score, sequence, flags);
    }

    public static int ComputeBloomByteLength(int uniqueKeyCount) =>
        uniqueKeyCount <= 0 ? 0 : Math.Max(64, (int)(((long)uniqueKeyCount * BloomBitsPerKey + 7) / 8));

    public static void ComputeBloomHashes(ReadOnlySpan<byte> utf8Key, out uint h1, out uint h2)
    {
        // FNV-1a for the base hash, a murmur-style mix for the step; the step is forced odd so probes never collapse.
        uint fnv = 2166136261;
        uint mix = 0x9747B28C;
        foreach (byte b in utf8Key)
        {
            fnv = (fnv ^ b) * 16777619;
            mix = (mix ^ b) * 0x5BD1E995;
            mix ^= mix >> 15;
        }

        mix ^= mix >> 16;
        mix *= 0x85EBCA6B;
        mix ^= mix >> 13;
        mix *= 0xC2B2AE35;
        mix ^= mix >> 16;

        h1 = fnv;
        h2 = mix | 1u;
    }

    public static void SetBloomBit(byte[] bloom, ReadOnlySpan<byte> utf8Key)
    {
        ComputeBloomHashes(utf8Key, out uint h1, out uint h2);
        ulong bitCount = (ulong)bloom.Length * 8;
        for (int k = 0; k < BloomProbeCount; k++)
        {
            ulong bit = ((ulong)h1 + (ulong)k * h2) % bitCount;
            bloom[bit >> 3] |= (byte)(1 << (int)(bit & 7));
        }
    }

    public static bool MayContain(byte[] bloom, ReadOnlySpan<byte> utf8Key)
    {
        // An index with zero keys has an empty bitset and contains nothing.
        if (bloom.Length == 0)
            return false;

        ComputeBloomHashes(utf8Key, out uint h1, out uint h2);
        ulong bitCount = (ulong)bloom.Length * 8;
        for (int k = 0; k < BloomProbeCount; k++)
        {
            ulong bit = ((ulong)h1 + (ulong)k * h2) % bitCount;
            if ((bloom[bit >> 3] & (1 << (int)(bit & 7))) == 0)
                return false;
        }

        return true;
    }
}
