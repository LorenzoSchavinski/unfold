using System;
using System.IO;

namespace Unfold.Dictionary;

// Upgrades a v1 keys.bin (no postings.bin) to the v3 block index in place, so older packs need no re-download.
internal static class DiskKeyIndexMigrator
{
    private const int KeysVersionV1 = 1;
    private const int V1MinKeyRecordBytes = 1 + sizeof(int);
    private const string KeysTempFileName = "keys.v3.tmp";
    private const string PostingsTempFileName = "postings.v3.tmp";

    public static bool TryMigrateV1Keys(string packDirectory)
    {
        SweepInterruptedMigration(packDirectory);
        string keysPath = Path.Combine(packDirectory, CompiledPackFormat.KeysFileName);
        if (!File.Exists(keysPath))
        {
            return false;
        }

        string keysTempPath = Path.Combine(packDirectory, KeysTempFileName);
        string postingsTempPath = Path.Combine(packDirectory, PostingsTempFileName);
        try
        {
            using (DiskKeyIndexBuilder builder = new DiskKeyIndexBuilder(packDirectory))
            {
                using (BinaryReader reader = DiskKeyIndexBuilder.OpenSequentialRead(keysPath, DiskKeyIndexBuilder.FileBufferBytes))
                {
                    if (!TryCopyV1Postings(reader, builder))
                    {
                        return false;
                    }
                }

                builder.Complete(keysTempPath, postingsTempPath);
            }

            // Postings move first: if keys.bin is still v1 after a crash, the next migration simply reruns.
            File.Move(postingsTempPath, Path.Combine(packDirectory, DiskKeyIndexFormat.PostingsFileName), overwrite: true);
            File.Move(keysTempPath, keysPath, overwrite: true);
            return true;
        }
        catch
        {
            File.Delete(keysTempPath);
            File.Delete(postingsTempPath);
            throw;
        }
    }

    private static void SweepInterruptedMigration(string packDirectory)
    {
        try
        {
            foreach (string runDirectory in Directory.EnumerateDirectories(packDirectory, DiskKeyIndexBuilder.RunDirectoryPrefix + "*"))
            {
                Directory.Delete(runDirectory, recursive: true);
            }

            File.Delete(Path.Combine(packDirectory, KeysTempFileName));
            File.Delete(Path.Combine(packDirectory, PostingsTempFileName));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: migration uses a fresh run directory and recreates the temp files, so leftovers only waste disk.
        }
    }

    private static bool TryCopyV1Postings(BinaryReader reader, DiskKeyIndexBuilder builder)
    {
        if (reader.BaseStream.Length < CompiledPackFormat.HeaderSize
            || reader.ReadUInt32() != DiskKeyIndexFormat.MagicKeys
            || reader.ReadInt32() != KeysVersionV1)
        {
            return false;
        }

        int keyCount = CompiledPackFormat.ReadCount(reader, V1MinKeyRecordBytes);
        for (int i = 0; i < keyCount; i++)
        {
            string key = reader.ReadString();
            int postingCount = CompiledPackFormat.ReadCount(reader, DiskKeyIndexFormat.PostingBytesV2);
            for (int j = 0; j < postingCount; j++)
            {
                builder.Add(key, DiskKeyIndexFormat.ReadPostingV2(reader));
            }
        }

        return true;
    }
}
