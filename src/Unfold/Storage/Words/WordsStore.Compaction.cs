using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unfold.Models;
using Unfold.Services;

namespace Unfold.Storage;

public sealed partial class WordsStore
{
    // Caller must hold _gate. State moves to the new generation only after compaction fully succeeds.
    private void TryCompactLocked()
    {
        if (_deadOpsCount < CompactionDeadOpsThreshold || _deadOpsCount * 2 < _totalOps) return;

        if (_utcNow() - _lastCompactFailureUtc < CompactionRetryCooldown) return;

        int nextPayloadGen = _activePayloadGen + 1;
        IReadOnlyList<WordRecordHeader> compactedHeaders;
        try
        {
            WordsJournalCodec.CompactAtomically(
                _directoryPath, _indexPath, _byId.Values.ToList(), nextPayloadGen, out compactedHeaders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ops stay durable. The cooldown stops a bad payload recopying files under _gate each write.
            AppErrorLog.Write("WordsStore.Compact", ex);
            _lastCompactFailureUtc = _utcNow();
            return;
        }

        _activePayloadGen = nextPayloadGen;
        foreach (WordRecordHeader updated in compactedHeaders)
        {
            IndexLocked(updated);
        }

        _totalOps = compactedHeaders.Count;
        _deadOpsCount = 0;
    }
}
