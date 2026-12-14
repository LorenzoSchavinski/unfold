using System;
using System.Buffers;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Unfold.Dictionary;

internal static class JsonArrayStreamReader
{
    private const int ChunkBytes = 64 * 1024;
    private const int RowsPerCancellationCheck = 256;
    private static ReadOnlySpan<byte> Utf8Bom => new byte[] { 0xEF, 0xBB, 0xBF };

    // Parses one row at a time so arrays of tens of MB never sit in memory whole.
    public static void ForEachRow(Stream stream, string bankName, Action<JsonElement> onRow, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        int length = 0;
        int rowCount = 0;
        bool isFinalBlock = false;
        bool bomChecked = false;
        JsonReaderState state = default;
        try
        {
            while (!isFinalBlock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (length == buffer.Length)
                {
                    byte[] grown = ArrayPool<byte>.Shared.Rent(length * 2);
                    buffer.AsSpan(0, length).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }

                int read = stream.Read(buffer, length, buffer.Length - length);
                length += read;
                isFinalBlock = read == 0;

                if (!bomChecked)
                {
                    // A stream can return fewer bytes than the BOM; keep reading until it can be ruled out.
                    if (length < Utf8Bom.Length && !isFinalBlock)
                    {
                        continue;
                    }

                    bomChecked = true;
                    if (buffer.AsSpan(0, length).StartsWith(Utf8Bom))
                    {
                        length -= Utf8Bom.Length;
                        buffer.AsSpan(Utf8Bom.Length, length).CopyTo(buffer);
                    }
                }

                Utf8JsonReader reader = new(buffer.AsSpan(0, length), isFinalBlock, state);
                int consumed = 0;
                while (reader.Read())
                {
                    if (reader.CurrentDepth > 0)
                    {
                        // A row cut by the chunk end is retried after the next read.
                        Utf8JsonReader probe = reader;
                        if (!probe.TrySkip())
                        {
                            break;
                        }

                        using JsonDocument row = JsonDocument.ParseValue(ref reader);
                        onRow(row.RootElement);
                        if (++rowCount % RowsPerCancellationCheck == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                    }
                    else if (reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.EndArray))
                    {
                        throw new InvalidDataException($"{bankName} must contain a JSON array.");
                    }

                    consumed = (int)reader.BytesConsumed;
                    state = reader.CurrentState;
                }

                length -= consumed;
                buffer.AsSpan(consumed, length).CopyTo(buffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
