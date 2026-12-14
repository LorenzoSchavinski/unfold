using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Unfold.Models;
using Gdi = System.Drawing;
using GdiDrawing2D = System.Drawing.Drawing2D;
using GdiImaging = System.Drawing.Imaging;

namespace Unfold.Overlays;

// Renders the mode seal from the design source icons (Unfold-modes/icons/context.svg and dictionary.svg).
// Both renderers share the same 128-unit geometry so the WPF and tray icons stay identical.
public static class ModeIconFactory
{
    private const double Frame = 128;
    private const double PlateRadius = 30;
    private const double PlateStrokeWidth = 2;
    private const int WindowIconPixels = 64;
    private const int MinTrayPixels = 16;
    private const int MaxTrayPixels = 64;
    private const double DeviceIndependentDpi = 96;

    // Absolute tolerance in 128-unit icon space; at the 64px maximum this is about 0.01px.
    private const double FlatteningTolerance = 0.02;

    private static readonly Rect PlateBounds = new(3, 3, 122, 122);
    private static readonly Color PlateTop = Color.FromRgb(0x24, 0x33, 0x38);
    private static readonly Color PlateBottom = Color.FromRgb(0x0C, 0x15, 0x1B);
    private static readonly Color PlateStroke = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);

    // Gradient end points in bounding box units; every source gradient starts at the box origin.
    private static readonly Point PlateGradientEnd = new(0.3, 1);
    private static readonly Point SheetGradientEnd = new(1, 1);

    private static readonly Shape Back = Shape.FromSvgPath(
        "M25 29Q25 24 30 26L47 34V71Q47 82 59 87L73 94L62 101Q25 92 25 67Z");
    private static readonly Shape Page = Shape.FromSvgPath(
        "M103 23Q103 19 98 21L71 34Q66 36 66 43V80Q66 91 55 94L47 95Q59 103 69 101L88 93Q103 86 103 68Z");
    private static readonly Shape Fold = Shape.FromSvgPath(
        "M47 95Q64 98 73 89L96 74Q102 70 103 65V72Q103 86 88 93L69 101Q58 103 47 95Z");

    // Icons are created and consumed on the UI thread, so the caches need no locking.
    private static readonly Dictionary<UnfoldMode, DrawingImage> SealIcons = new();
    private static readonly Dictionary<UnfoldMode, ImageSource> WindowIcons = new();

    public static DrawingImage CreateSealIcon(UnfoldMode mode)
    {
        if (SealIcons.TryGetValue(mode, out DrawingImage? cached))
            return cached;

        DrawingImage icon = new(BuildSealDrawing(ModeVisuals.Get(mode)));
        icon.Freeze();
        SealIcons.Add(mode, icon);
        return icon;
    }

    public static ImageSource CreateWindowIcon(UnfoldMode mode)
    {
        if (WindowIcons.TryGetValue(mode, out ImageSource? cached))
            return cached;

        DrawingVisual visual = new();
        using (DrawingContext context = visual.RenderOpen())
            context.DrawImage(CreateSealIcon(mode), new Rect(0, 0, WindowIconPixels, WindowIconPixels));

        RenderTargetBitmap bitmap = new(
            WindowIconPixels, WindowIconPixels, DeviceIndependentDpi, DeviceIndependentDpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        WindowIcons.Add(mode, bitmap);
        return bitmap;
    }

    public static Gdi.Icon CreateTrayIcon(UnfoldMode mode, Gdi.Size size)
    {
        int width = Math.Clamp(size.Width, MinTrayPixels, MaxTrayPixels);
        int height = Math.Clamp(size.Height, MinTrayPixels, MaxTrayPixels);

        using Gdi.Bitmap bitmap = new(width, height, GdiImaging.PixelFormat.Format32bppArgb);
        using (Gdi.Graphics graphics = Gdi.Graphics.FromImage(bitmap))
            DrawTraySeal(graphics, ModeVisuals.Get(mode), width, height);

        IntPtr hIcon = bitmap.GetHicon();
        Gdi.Icon icon;
        bool destroyed;
        try
        {
            // FromHandle does not own hIcon; Clone copies it into an icon that owns its own handle.
            using Gdi.Icon borrowed = Gdi.Icon.FromHandle(hIcon);
            icon = (Gdi.Icon)borrowed.Clone();
        }
        finally
        {
            // Throwing here would mask an exception from Clone, so the failure is reported after the try.
            destroyed = DestroyIcon(hIcon);
        }

        if (!destroyed)
        {
            int error = Marshal.GetLastPInvokeError();
            icon.Dispose();
            throw new Win32Exception(error);
        }
        return icon;
    }

    private static DrawingGroup BuildSealDrawing(ModePalette palette)
    {
        Pen plateStroke = new(new SolidColorBrush(PlateStroke), PlateStrokeWidth);
        plateStroke.Freeze();

        DrawingGroup group = new();
        // Transparent frame keeps the image at the full 128-unit viewBox instead of the plate stroke bounds.
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, Frame, Frame))));
        group.Children.Add(new GeometryDrawing(
            CreateWpfGradient(PlateGradientEnd, PlateTop, PlateBottom),
            plateStroke,
            new RectangleGeometry(PlateBounds, PlateRadius, PlateRadius)));
        group.Children.Add(new GeometryDrawing(
            CreateWpfGradient(SheetGradientEnd, palette.BackTop, palette.BackBottom), null, Back.Geometry));
        group.Children.Add(new GeometryDrawing(
            CreateWpfGradient(SheetGradientEnd, palette.PageTop, palette.PageMid, palette.PageBottom), null, Page.Geometry));
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(palette.FoldColor), null, Fold.Geometry));
        group.Freeze();
        return group;
    }

    private static LinearGradientBrush CreateWpfGradient(Point end, params Color[] colors)
    {
        GradientStopCollection stops = new(colors.Length);
        for (int i = 0; i < colors.Length; i++)
            stops.Add(new GradientStop(colors[i], (double)i / (colors.Length - 1)));

        // Default RelativeToBoundingBox mapping matches SVG objectBoundingBox gradients.
        LinearGradientBrush brush = new(stops, new Point(0, 0), end);
        brush.Freeze();
        return brush;
    }

    private static void DrawTraySeal(Gdi.Graphics graphics, ModePalette palette, int width, int height)
    {
        graphics.SmoothingMode = GdiDrawing2D.SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = GdiDrawing2D.PixelOffsetMode.HighQuality;
        graphics.CompositingQuality = GdiDrawing2D.CompositingQuality.HighQuality;
        graphics.Clear(Gdi.Color.Transparent);

        float scale = (float)(Math.Min(width, height) / Frame);
        graphics.TranslateTransform((width - (float)Frame * scale) / 2f, (height - (float)Frame * scale) / 2f);
        graphics.ScaleTransform(scale, scale);
        float devicePixel = 1f / scale;

        Gdi.RectangleF plateBounds = ToGdi(PlateBounds);
        using (GdiDrawing2D.GraphicsPath plate = CreateRoundedRectangle(plateBounds, (float)PlateRadius))
        using (GdiDrawing2D.LinearGradientBrush plateFill = CreateGdiGradient(plateBounds, PlateGradientEnd, devicePixel, PlateTop, PlateBottom))
        using (Gdi.Pen plateStroke = new(ToGdi(PlateStroke), (float)PlateStrokeWidth))
        {
            graphics.FillPath(plateFill, plate);
            graphics.DrawPath(plateStroke, plate);
        }

        using (GdiDrawing2D.GraphicsPath back = Back.CreateGdiPath())
        using (GdiDrawing2D.LinearGradientBrush backFill = CreateGdiGradient(Back.Bounds, SheetGradientEnd, devicePixel, palette.BackTop, palette.BackBottom))
            graphics.FillPath(backFill, back);

        using (GdiDrawing2D.GraphicsPath page = Page.CreateGdiPath())
        using (GdiDrawing2D.LinearGradientBrush pageFill = CreateGdiGradient(Page.Bounds, SheetGradientEnd, devicePixel, palette.PageTop, palette.PageMid, palette.PageBottom))
            graphics.FillPath(pageFill, page);

        using (GdiDrawing2D.GraphicsPath fold = Fold.CreateGdiPath())
        using (Gdi.SolidBrush foldFill = new(ToGdi(palette.FoldColor)))
            graphics.FillPath(foldFill, fold);
    }

    // GDI+ tiles linear gradients instead of padding them like SVG, so the gradient line is stretched
    // to cover the whole box plus one device pixel of antialiasing, with stops remapped to keep their places.
    private static GdiDrawing2D.LinearGradientBrush CreateGdiGradient(
        Gdi.RectangleF bounds, Point end, float antialiasMargin, params Color[] colors)
    {
        double marginX = antialiasMargin / bounds.Width;
        double marginY = antialiasMargin / bounds.Height;
        double lengthSquared = end.X * end.X + end.Y * end.Y;
        double tMin = 0;
        double tMax = 1;
        foreach (Point corner in new[]
        {
            new Point(-marginX, -marginY),
            new Point(1 + marginX, -marginY),
            new Point(-marginX, 1 + marginY),
            new Point(1 + marginX, 1 + marginY),
        })
        {
            double t = (corner.X * end.X + corner.Y * end.Y) / lengthSquared;
            tMin = Math.Min(tMin, t);
            tMax = Math.Max(tMax, t);
        }

        double span = tMax - tMin;
        GdiDrawing2D.ColorBlend blend = new(colors.Length + 2);
        blend.Colors[0] = ToGdi(colors[0]);
        blend.Positions[0] = 0f;
        for (int i = 0; i < colors.Length; i++)
        {
            double offset = (double)i / (colors.Length - 1);
            blend.Colors[i + 1] = ToGdi(colors[i]);
            blend.Positions[i + 1] = (float)((offset - tMin) / span);
        }
        blend.Colors[colors.Length + 1] = ToGdi(colors[^1]);
        blend.Positions[colors.Length + 1] = 1f;

        GdiDrawing2D.LinearGradientBrush brush = new(
            new Gdi.PointF((float)(end.X * tMin), (float)(end.Y * tMin)),
            new Gdi.PointF((float)(end.X * tMax), (float)(end.Y * tMax)),
            blend.Colors[0],
            blend.Colors[^1])
        {
            InterpolationColors = blend,
        };

        // Map brush unit space onto the box, as SVG objectBoundingBox units do.
        using GdiDrawing2D.Matrix boxTransform = new(bounds.Width, 0, 0, bounds.Height, bounds.X, bounds.Y);
        brush.Transform = boxTransform;
        return brush;
    }

    private static GdiDrawing2D.GraphicsPath CreateRoundedRectangle(Gdi.RectangleF bounds, float radius)
    {
        float diameter = radius * 2;
        GdiDrawing2D.GraphicsPath path = new();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Gdi.PointF ToGdi(Point point) => new((float)point.X, (float)point.Y);

    private static Gdi.RectangleF ToGdi(Rect rect) =>
        new((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height);

    private static Gdi.Color ToGdi(Color color) => Gdi.Color.FromArgb(color.A, color.R, color.G, color.B);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    // One SVG path: frozen WPF geometry plus its flattened polygons and tight bounds for GDI+.
    private sealed record Shape(PathGeometry Geometry, Gdi.PointF[][] Polygons, Gdi.RectangleF Bounds)
    {
        public static Shape FromSvgPath(string data)
        {
            PathGeometry geometry = new(PathFigureCollection.Parse(data)) { FillRule = FillRule.Nonzero };
            geometry.Freeze();
            return new Shape(geometry, Flatten(geometry), ToGdi(geometry.Bounds));
        }

        public GdiDrawing2D.GraphicsPath CreateGdiPath()
        {
            GdiDrawing2D.GraphicsPath path = new(GdiDrawing2D.FillMode.Winding);
            foreach (Gdi.PointF[] polygon in Polygons)
                path.AddPolygon(polygon);
            return path;
        }

        private static Gdi.PointF[][] Flatten(PathGeometry geometry)
        {
            PathGeometry flat = geometry.GetFlattenedPathGeometry(FlatteningTolerance, ToleranceType.Absolute);
            Gdi.PointF[][] polygons = new Gdi.PointF[flat.Figures.Count][];
            for (int i = 0; i < flat.Figures.Count; i++)
            {
                PathFigure figure = flat.Figures[i];
                List<Gdi.PointF> points = [ToGdi(figure.StartPoint)];
                foreach (PathSegment segment in figure.Segments)
                {
                    switch (segment)
                    {
                        case PolyLineSegment polyLine:
                            foreach (Point point in polyLine.Points)
                                points.Add(ToGdi(point));
                            break;
                        case LineSegment line:
                            points.Add(ToGdi(line.Point));
                            break;
                        default:
                            throw new InvalidOperationException($"Flattened geometry contained {segment.GetType().Name}.");
                    }
                }
                polygons[i] = points.ToArray();
            }
            return polygons;
        }
    }
}
