using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Unfold.UI.Dictionary;

// Saved records reopened as pinned cards, keyed by record id so reopening a record focuses its open card.
internal sealed class DictionaryReopenedCards
{
    private readonly Dictionary<string, DictionaryPopupSlot> _byRecordId = new(StringComparer.Ordinal);

    public bool TryGet(string recordId, [NotNullWhen(true)] out DictionaryPopupSlot? slot) =>
        _byRecordId.TryGetValue(recordId, out slot);

    public void Track(string recordId, DictionaryPopupSlot slot) => _byRecordId[recordId] = slot;

    public void Forget(DictionaryPopupSlot slot)
    {
        // Removing while enumerating is safe since .NET Core 3.0.
        foreach (KeyValuePair<string, DictionaryPopupSlot> kv in _byRecordId)
            if (ReferenceEquals(kv.Value, slot)) _byRecordId.Remove(kv.Key);
    }

    public void Clear() => _byRecordId.Clear();
}
