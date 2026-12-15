using System;
using System.Collections.Generic;
using Unfold.Dictionary;
using Unfold.Models;
using Slot = Unfold.UI.Dictionary.DictionaryPopupSlot;

namespace Unfold.UI.Dictionary;

// Parent and child queries over the open card stack.
internal static class DictionaryPopupTree
{
    public static bool IsEngaged(this List<Slot> slots, Slot slot, ScreenPoint cursor) => slot.IsSelfEngaged(cursor) ||
        slots.Exists(c => c.IsDescendantOf(slot) && (c.IsLocked || c.IsSelfEngaged(cursor)));

    public static bool HasDirectChild(this List<Slot> slots, Slot parent, string query) =>
        slots.Exists(s => ReferenceEquals(s.Parent, parent) && s.Query == query);

    public static bool HasUnlockedRootFor(this List<Slot> slots, CaptureContext c) =>
        slots.Exists(s => s is { Parent: null, IsLocked: false, IsNotice: false, Capture: { } e } &&
            string.Equals(e.SourceAppTitle, c.SourceAppTitle, StringComparison.OrdinalIgnoreCase) &&
            e.Term == c.Term && e.CursorSpan == c.CursorSpan);

    public static bool IsDuplicateWordChild(this List<Slot> slots, Slot parent, string term, DictionaryLookupResult result)
    {
        if (slots.HasDirectChild(parent, term)) return true;
        if (result.Matches.Count == 0) return false;
        DictionaryTermMatch p = result.Matches[0];
        return slots.MatchesParentOrChild(parent, p.MatchedSurface) || slots.MatchesParentOrChild(parent, p.Expression);
    }

    private static bool MatchesParentOrChild(this List<Slot> slots, Slot parent, string q) =>
        q.Length > 0 && (string.Equals(q, parent.Query, StringComparison.OrdinalIgnoreCase) || slots.HasDirectChild(parent, q));
}
