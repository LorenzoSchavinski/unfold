using System;
using System.IO;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI.Dictionary;

// One save button write. A failed intent is kept on the card so Retry replays that exact write
// instead of toggling against a store that may have changed since.
internal abstract record SaveWriteIntent
{
    internal abstract bool LeavesSaved { get; }
    internal abstract string FailureMessage { get; }
    internal abstract WordsWriteResult Execute(WordsStore words);
    internal abstract bool IsSatisfied(WordsStore words);
}

internal sealed record SaveEntryIntent(WordUpsertRequest Request) : SaveWriteIntent
{
    internal override bool LeavesSaved => true;
    internal override string FailureMessage => "Could not save word.";
    internal override WordsWriteResult Execute(WordsStore words) => words.TrySave(Request);
    internal override bool IsSatisfied(WordsStore words) => words.HasMatchingSave(Request.Mode, words.ComputeDedupeKey(Request));
}

internal sealed record RemoveEntryIntent(string RecordId, string DedupeKey) : SaveWriteIntent
{
    internal override bool LeavesSaved => false;
    internal override string FailureMessage => "Could not remove saved word.";
    internal override WordsWriteResult Execute(WordsStore words) => words.TryRemove(RecordId);
    internal override bool IsSatisfied(WordsStore words) => !words.HasMatchingSave(UnfoldMode.Dictionary, DedupeKey);
}

internal static class DictionaryCardSaveHelper
{
    private const string RecentFailedContext = "Recording recent dictionary entry failed";

    // Recent writes flush to disk, so they run off the UI thread. Call once the card is on screen.
    internal static void RecordRecent(WordsStore words, DictionaryCardWindow card, CaptureContext? capture)
    {
        if (card.TryBuildSnapshotRequest(WordCollectionKind.Recent, capture) is not { } request) return;
        _ = Task.Run(() =>
        {
            try
            {
                WordsWriteResult result = words.TryRecordRecent(request);
                if (!result.Succeeded) AppErrorLog.Write(RecentFailedContext, new IOException(result.ErrorMessage));
            }
            catch (Exception ex) { AppErrorLog.Write(RecentFailedContext, ex); }
        });
    }

    internal static void RefreshSavedState(WordsStore words, DictionaryCardWindow card, CaptureContext? capture, string? explicitKey = null)
    {
        bool saved = !string.IsNullOrWhiteSpace(explicitKey) && words.HasMatchingSave(UnfoldMode.Dictionary, explicitKey);
        if (!saved && card.TryBuildSnapshotRequest(WordCollectionKind.Saved, capture) is { } req)
            saved = words.HasMatchingSave(UnfoldMode.Dictionary, words.ComputeDedupeKey(req));
        card.SetSavedState(saved);

        if (card.FailedSaveIntent is not { } failed || !failed.IsSatisfied(words)) return;
        card.FailedSaveIntent = null;
        card.ShowSaveError(null);
    }

    // Only successful writes return their intent. The popup closes on save and stays open on removal.
    internal static SaveWriteIntent? HandleSaveToggle(WordsStore words, DictionaryCardWindow card, CaptureContext? capture)
    {
        if (card.TryBuildSnapshotRequest(WordCollectionKind.Saved, capture) is not { } req) return null;
        string key = words.ComputeDedupeKey(req);
        SaveWriteIntent intent = words.FindMatchingSave(UnfoldMode.Dictionary, key) is { } existing
            ? new RemoveEntryIntent(existing.Id, key)
            : new SaveEntryIntent(req);
        return Apply(words, card, intent);
    }

    internal static SaveWriteIntent? HandleRetrySave(WordsStore words, DictionaryCardWindow card) =>
        card.FailedSaveIntent is { } failed ? Apply(words, card, failed) : null;

    // On failure the button keeps its state: the store did not change.
    private static SaveWriteIntent? Apply(WordsStore words, DictionaryCardWindow card, SaveWriteIntent intent)
    {
        WordsWriteResult result = intent.Execute(words);
        if (!result.Succeeded)
        {
            card.FailedSaveIntent = intent;
            card.ShowSaveError(intent.FailureMessage);
            return null;
        }

        card.FailedSaveIntent = null;
        card.SetSavedState(intent.LeavesSaved);
        card.ShowSaveError(null);
        return intent;
    }
}
