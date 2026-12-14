using Unfold.Models;

namespace Unfold.Capture;

public enum CaptureFailureReason
{
    None,
    NoTextAtCursor,
    OcrUnavailable,
    CaptureBlocked,
    NoSelection,
    SelectionCopyFailed,
    NoTextInRegion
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
        CaptureFailureReason.NoTextInRegion => "No text found in the selected area",
        CaptureFailureReason.NoTextAtCursor => "No word found under cursor",
        CaptureFailureReason.OcrUnavailable => "Couldn't read text here",
        CaptureFailureReason.CaptureBlocked => "Couldn't read text in this window",
        CaptureFailureReason.NoSelection => "No selected text found",
        CaptureFailureReason.SelectionCopyFailed => "Couldn't read selected text",
        _ => "Couldn't capture text"
    };

    public string FailureGuidance => FailureReason switch
    {
        CaptureFailureReason.NoTextInRegion => "Include the whole character and a little space around it. Check that Windows OCR supports the language.",
        CaptureFailureReason.NoTextAtCursor => "Move directly over a word, or press the region capture shortcut and drag a box around the text.",
        CaptureFailureReason.OcrUnavailable => "This app didn't expose text and Windows OCR has no language pack ready. Add an OCR language pack in Windows language settings.",
        CaptureFailureReason.CaptureBlocked => "This window blocked hover capture. Press the region capture shortcut and drag a box around the text instead.",
        CaptureFailureReason.NoSelection => "Press the region capture shortcut and drag a box around a word or phrase, or hold your hover key over a word.",
        CaptureFailureReason.SelectionCopyFailed => "Try copying manually or use hover lookup in this app.",
        _ => "Try hovering directly over a word, or press the region capture shortcut and drag a box around the text."
    };
}
