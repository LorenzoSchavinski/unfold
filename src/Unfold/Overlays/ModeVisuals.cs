using System;
using System.Collections.Generic;
using System.Windows.Media;
using Unfold.Models;

namespace Unfold.Overlays;

public sealed record ModePalette(
    UnfoldMode Mode,
    string Label,
    string AccentHex,
    Color AccentColor,
    Color PageTop,
    Color PageMid,
    Color PageBottom,
    Color BackTop,
    Color BackBottom,
    Color FoldColor,
    Color DarkGlassTop,
    Color DarkGlassMid,
    Color DarkGlassBottom,
    Color DarkRimTop,
    Color DarkRimBottom,
    Color DarkCenterLine,
    Color LightGlassTop,
    Color LightGlassMid,
    Color LightGlassBottom,
    Color LightRimTop,
    Color LightRimBottom,
    Color LightCenterLine,
    Color LightChosenText);

public static class ModeVisuals
{
    private static readonly ModePalette Explain = new(
        UnfoldMode.Explain,
        "Explain",
        AccentHex(0x60E8B0),
        Rgb(0x60E8B0),
        PageTop: Rgb(0xDAFFED),
        PageMid: Rgb(0x6CF5B6),
        PageBottom: Rgb(0x28D594),
        BackTop: Rgb(0x368775),
        BackBottom: Rgb(0x37DAB1),
        FoldColor: Rgb(0x249477),
        DarkGlassTop: Rgb(0x265B49),
        DarkGlassMid: Argb(0x941E4A3B),
        DarkGlassBottom: Rgb(0x193D31),
        DarkRimTop: Rgb(0x60E8B0),
        DarkRimBottom: Rgb(0x2E9B72),
        DarkCenterLine: Argb(0x6686F5C8),
        LightGlassTop: Rgb(0xE6FBF1),
        LightGlassMid: Argb(0x9ED4F6E6),
        LightGlassBottom: Rgb(0xC2EEDB),
        LightRimTop: Rgb(0x67D8A8),
        LightRimBottom: Rgb(0x3AB482),
        LightCenterLine: Argb(0x40249477),
        LightChosenText: Rgb(0x113D2B));

    private static readonly ModePalette Dictionary = new(
        UnfoldMode.Dictionary,
        "Dictionary",
        AccentHex(0xBC9BFD),
        Rgb(0xBC9BFD),
        PageTop: Rgb(0xF5EDFF),
        PageMid: Rgb(0xC4A1FF),
        PageBottom: Rgb(0x9564FF),
        BackTop: Rgb(0x7153BE),
        BackBottom: Rgb(0xA783FF),
        FoldColor: Rgb(0x7345C9),
        DarkGlassTop: Rgb(0x604F80),
        DarkGlassMid: Argb(0x8551436E),
        DarkGlassBottom: Rgb(0x45395E),
        DarkRimTop: Rgb(0xAC8BDE),
        DarkRimBottom: Rgb(0x755D9B),
        DarkCenterLine: Argb(0x42DEC7FF),
        LightGlassTop: Rgb(0xF2ECFF),
        LightGlassMid: Argb(0x94EBE1FF),
        LightGlassBottom: Rgb(0xDDCFF8),
        LightRimTop: Rgb(0xD4BFEC),
        LightRimBottom: Rgb(0xBEA6E6),
        LightCenterLine: Argb(0x3D896AB2),
        LightChosenText: Rgb(0x351E51));

    public static IReadOnlyList<ModePalette> All { get; } = [Explain, Dictionary];

    public static ModePalette Get(UnfoldMode mode) => mode switch
    {
        UnfoldMode.Explain => Explain,
        UnfoldMode.Dictionary => Dictionary,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown mode."),
    };

    private static string AccentHex(uint rgb) => $"#{rgb:X6}";

    private static Color Rgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Color Argb(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
