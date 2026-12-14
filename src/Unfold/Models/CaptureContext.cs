namespace Unfold.Models;

public enum CaptureTriggerKind { Hover, Selection, NestedTerm }

public sealed record ScreenPoint(int PhysicalX, int PhysicalY);

public sealed record CursorTextSpan(string LineText, int CursorOffset);

public sealed record CaptureContext(
    string Term,
    string SurroundingParagraph,
    string SourceAppTitle,
    ScreenPoint AnchorPoint,
    CaptureTriggerKind TriggerKind,
    string? TopicHint = null,
    string CaptureSource = "Unknown",
    long CaptureMs = 0,
    CursorTextSpan? CursorSpan = null
);
