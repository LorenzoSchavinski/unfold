using Unfold.Models;

namespace Unfold.Capture;

public enum CaptureFailureReason
{
    None,
    NoTextAtCursor,
    OcrUnavailable,
    CaptureBlocked,
    NoSelection,
    SelectionCopyFailed
}

public sealed record CaptureAttemptResult(
    CaptureContext? Context,
    CaptureFailureReason FailureReason,
    ScreenPoint AnchorPoint,
    string? Detail = null)
{
    public bool Succeeded => Context is not null;

    public string FailureTitle => FailureReason switch
    {
        CaptureFailureReason.NoTextAtCursor => "No word found under cursor",
        CaptureFailureReason.OcrUnavailable => "Couldn't read text here",
        CaptureFailureReason.CaptureBlocked => "Couldn't read text in this window",
        CaptureFailureReason.NoSelection => "No selected text found",
        CaptureFailureReason.SelectionCopyFailed => "Couldn't read selected text",
        _ => "Couldn't capture text"
    };

    public string FailureGuidance => FailureReason switch
    {
        CaptureFailureReason.NoTextAtCursor => "Move directly over a word, or highlight text and press Ctrl+Shift+U.",
        CaptureFailureReason.OcrUnavailable => "This app didn't expose text and Windows OCR has no language pack ready. Highlight text and press Ctrl+Shift+U instead.",
        CaptureFailureReason.CaptureBlocked => "This window blocked hover capture. Highlight the text and press Ctrl+Shift+U instead.",
        CaptureFailureReason.NoSelection => "Highlight a word or phrase first, then press Ctrl+Shift+U, or hold your hover key over a word.",
        CaptureFailureReason.SelectionCopyFailed => "Try copying manually or use hover lookup in this app.",
        _ => "Try hovering directly over a word or selecting text and pressing Ctrl+Shift+U."
    };
}
