using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Unfold.Capture;

internal static class ClipboardSnapshotHelper
{
    internal const string ExcludeFromMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    internal const string CanIncludeInHistoryFormat = "CanIncludeInClipboardHistory";
    internal const string CanUploadToCloudFormat = "CanUploadToCloudClipboard";

    // WPF's Clipboard already retries internally, so a few outer attempts suffice without stalling the UI thread.
    private const int ClipboardMaxAttempts = 3;
    private const int ClipboardRetryDelayMs = 15;
    private const int CopyPollIntervalMs = 15;
    private const int CopyPollTimeoutMs = 250;

    // Clipboard calls fail with ExternalException (COMException included) while another process holds the
    // clipboard open, so each operation is retried on the STA dispatcher before giving up.
    public static async Task<T> RunClipboardAsync<T>(Dispatcher dispatcher, Func<T> operation)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await dispatcher.InvokeAsync(operation).Task.ConfigureAwait(false);
            }
            catch (ExternalException) when (attempt < ClipboardMaxAttempts)
            {
            }

            await Task.Delay(ClipboardRetryDelayMs).ConfigureAwait(false);
        }
    }

    public static Task RunClipboardAsync(Dispatcher dispatcher, Action operation) =>
        RunClipboardAsync(dispatcher, () =>
        {
            operation();
            return true;
        });

    // Runs on the STA dispatcher. Returns the sequence of the sentinel state, or null when the clipboard holds
    // something else, since restoring over that would destroy newer data. A write that failed after setting the
    // sentinel (or an earlier attempt that did) still counts, so the restore never leaves the sentinel behind.
    // When this call wrote and the verification read is blocked by contention, the moved sequence is still
    // reported as owned; RestoreIfUnchanged skips anyway if a newer copy has landed since.
    public static uint? WriteSentinel(string sentinel, uint snapshotSeq)
    {
        bool wroteSentinel = false;
        if (NativeMethods.GetClipboardSequenceNumber() == snapshotSeq)
        {
            try
            {
                Clipboard.SetDataObject(CreateSentinelData(sentinel), copy: true);
                wroteSentinel = true;
            }
            catch (ExternalException) when (NativeMethods.GetClipboardSequenceNumber() != snapshotSeq)
            {
                wroteSentinel = true;
            }
        }

        // Read before the content check, so a copy landing in between makes the restore skip instead of clobber.
        uint seq = NativeMethods.GetClipboardSequenceNumber();
        try
        {
            return Clipboard.ContainsText() && string.Equals(Clipboard.GetText(), sentinel, StringComparison.Ordinal)
                ? seq
                : null;
        }
        catch (ExternalException) when (wroteSentinel && seq != snapshotSeq)
        {
            return seq;
        }
    }

    public static async Task<uint> WaitForClipboardChangeAsync(uint baselineSeq, CancellationToken cancellationToken)
    {
        for (int waitedMs = 0; waitedMs < CopyPollTimeoutMs; waitedMs += CopyPollIntervalMs)
        {
            await Task.Delay(CopyPollIntervalMs, cancellationToken).ConfigureAwait(false);
            uint seq = NativeMethods.GetClipboardSequenceNumber();
            if (seq != baselineSeq)
            {
                return seq;
            }
        }

        return baselineSeq;
    }

    // Keeps data out of Win+V history, Cloud Clipboard, and clipboard monitors. Markers the data already
    // carries are left as they are.
    public static void ExcludeFromHistory(DataObject data)
    {
        SetMarkerIfAbsent(data, ExcludeFromMonitorFormat, new byte[] { 0 });
        SetMarkerIfAbsent(data, CanIncludeInHistoryFormat, BitConverter.GetBytes(0));
        SetMarkerIfAbsent(data, CanUploadToCloudFormat, BitConverter.GetBytes(0));
    }

    // Built fresh per attempt because a failed SetDataObject may have consumed the marker streams.
    private static DataObject CreateSentinelData(string sentinel)
    {
        var data = new DataObject(DataFormats.UnicodeText, sentinel);
        ExcludeFromHistory(data);
        return data;
    }

    private static void SetMarkerIfAbsent(DataObject data, string format, byte[] value)
    {
        if (data.GetDataPresent(format, autoConvert: false))
        {
            return;
        }

        data.SetData(format, new MemoryStream(value));
    }
}

// Detached copy of every clipboard format the user's data depends on, so it survives the sentinel.
internal sealed class ClipboardSnapshot
{
    private const int ClipboardCantOpenHResult = unchecked((int)0x800401D0);
    private const int ConsistentReadAttempts = 3;

    // Formats Windows synthesizes or attaches as metadata; losing them on restore loses no user data.
    private static readonly HashSet<string> MetadataFormats = new(StringComparer.Ordinal)
    {
        DataFormats.Locale,
        DataFormats.OemText,
        ClipboardSnapshotHelper.ExcludeFromMonitorFormat,
        ClipboardSnapshotHelper.CanIncludeInHistoryFormat,
        ClipboardSnapshotHelper.CanUploadToCloudFormat,
        "Clipboard Viewer Ignore",
    };

    private readonly IReadOnlyList<Entry> _entries;

    private ClipboardSnapshot(IReadOnlyList<Entry> entries, uint sequence)
    {
        _entries = entries;
        Sequence = sequence;
    }

    public uint Sequence { get; }

    // Runs on the STA dispatcher. Returns null when any user format cannot be copied, because writing the
    // sentinel would then destroy that data for good, or when concurrent copies keep the read inconsistent.
    public static ClipboardSnapshot? Take()
    {
        for (int attempt = 0; attempt < ConsistentReadAttempts; attempt++)
        {
            uint seqBefore = NativeMethods.GetClipboardSequenceNumber();
            ClipboardSnapshot? snapshot = Read(seqBefore);
            // A copy landing mid-read would mix two clipboard states into one snapshot.
            if (NativeMethods.GetClipboardSequenceNumber() == seqBefore)
            {
                return snapshot;
            }
        }

        return null;
    }

    private static ClipboardSnapshot? Read(uint sequence)
    {
        IDataObject? data = Clipboard.GetDataObject();
        if (data is null)
        {
            return new ClipboardSnapshot(Array.Empty<Entry>(), sequence);
        }

        string[] formats = data.GetFormats(autoConvert: false);
        var entries = new List<Entry>(formats.Length);
        var uncloned = new List<string>();
        foreach (string format in formats)
        {
            object? value = TryClone(data, format);
            if (value is null)
            {
                uncloned.Add(format);
                continue;
            }

            entries.Add(new Entry(format, value));
        }

        bool hasUnicodeText = entries.Exists(entry => entry.Format == DataFormats.UnicodeText);
        return uncloned.TrueForAll(format => IsSynthesized(format, hasUnicodeText))
            ? new ClipboardSnapshot(entries, sequence)
            : null;
    }

    private static bool IsSynthesized(string format, bool hasUnicodeText) =>
        MetadataFormats.Contains(format) ||
        (hasUnicodeText && (format == DataFormats.Text || format == DataFormats.StringFormat));

    // Runs on the STA dispatcher. Newer content copied by the user or another app wins over the snapshot.
    public void RestoreIfUnchanged(uint ownedSeq)
    {
        if (NativeMethods.GetClipboardSequenceNumber() != ownedSeq)
        {
            return;
        }

        // Also covers a clipboard that held only droppable metadata formats.
        if (_entries.Count == 0)
        {
            Clipboard.Clear();
            return;
        }

        var restored = new DataObject();
        foreach (Entry entry in _entries)
        {
            // A fresh stream per attempt, since a failed SetDataObject may have consumed the previous one.
            object value = entry.Value is StreamBytes stream ? new MemoryStream(stream.Bytes) : entry.Value;
            restored.SetData(entry.Format, value, autoConvert: false);
        }

        // The original copy already reached clipboard history and the cloud; restoring it must not add a duplicate.
        ClipboardSnapshotHelper.ExcludeFromHistory(restored);
        Clipboard.SetDataObject(restored, copy: true);
    }

    private static object? TryClone(IDataObject data, string format)
    {
        try
        {
            return data.GetData(format, autoConvert: false) switch
            {
                string text => text,
                string[] items => (string[])items.Clone(),
                byte[] bytes => (byte[])bytes.Clone(),
                MemoryStream stream => new StreamBytes(stream.ToArray()),
                BitmapSource bitmap => Detach(bitmap),
                _ => null,
            };
        }
        catch (Exception ex) when (ex.HResult != ClipboardCantOpenHResult)
        {
            // Delayed-render providers can fail for one format in many ways; Read decides whether that format
            // is safe to drop. Clipboard contention is rethrown so the whole snapshot is retried.
            return null;
        }
    }

    // The clipboard bitmap wraps a GDI handle that goes stale once the clipboard changes, so copy the pixels.
    private static BitmapSource Detach(BitmapSource bitmap)
    {
        var copy = new WriteableBitmap(bitmap);
        copy.Freeze();
        return copy;
    }

    private readonly record struct Entry(string Format, object Value);

    private sealed record StreamBytes(byte[] Bytes);
}
