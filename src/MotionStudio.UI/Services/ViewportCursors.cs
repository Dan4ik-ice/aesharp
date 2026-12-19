using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace MotionStudio.UI.Services;

/// <summary>
/// Provides crisp custom desktop cursors for MotCut's Zoom and Hand viewport tools,
/// with safe fallback to standard cursors in headless/unit-test environments.
/// </summary>
public static class ViewportCursors
{
    private static readonly Lazy<Cursor> LazyZoomIn = new(() => CreateSafeCursor(BuildZoomBitmap(isZoomIn: true), new PixelPoint(10, 10), StandardCursorType.Cross));
    private static readonly Lazy<Cursor> LazyZoomOut = new(() => CreateSafeCursor(BuildZoomBitmap(isZoomIn: false), new PixelPoint(10, 10), StandardCursorType.Cross));
    private static readonly Lazy<Cursor> LazyOpenHand = new(() => CreateSafeCursor(BuildHandBitmap(grabbing: false), new PixelPoint(12, 12), StandardCursorType.Hand));
    private static readonly Lazy<Cursor> LazyGrabbingHand = new(() => CreateSafeCursor(BuildHandBitmap(grabbing: true), new PixelPoint(12, 12), StandardCursorType.SizeAll));

    public static Cursor ZoomIn => LazyZoomIn.Value;
    public static Cursor ZoomOut => LazyZoomOut.Value;
    public static Cursor OpenHand => LazyOpenHand.Value;
    public static Cursor GrabbingHand => LazyGrabbingHand.Value;

    private static Cursor CreateSafeCursor(Func<WriteableBitmap?> bitmapFactory, PixelPoint hotSpot, StandardCursorType fallback)
    {
        if (Avalonia.Application.Current is null)
        {
            return new Cursor(fallback);
        }

        try
        {
            var bmp = bitmapFactory();
            if (bmp is not null)
            {
                return new Cursor(bmp, hotSpot);
            }
        }
        catch
        {
            // Fall back cleanly if platform cursor creation is unavailable
        }

        return new Cursor(fallback);
    }

    private static Func<WriteableBitmap?> BuildZoomBitmap(bool isZoomIn) => () =>
    {
        const int size = 24;
        var pixels = new byte[size * size * 4];

        // Magnifying glass lens centered at (9.5, 9.5), radius 6.5
        const double cx = 9.5;
        const double cy = 9.5;

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - cx;
                var dy = y - cy;
                var dist = Math.Sqrt(dx * dx + dy * dy);

                // Dark outer outline for visibility on bright media
                if (dist >= 4.4 && dist <= 8.2)
                {
                    BlendPixel(pixels, size, x, y, 0, 0, 0, 190);
                }

                // Subtle translucent glass lens fill
                if (dist < 5.6)
                {
                    BlendPixel(pixels, size, x, y, 20, 24, 34, 105);
                }

                // Crisp white ring
                if (dist >= 5.3 && dist <= 7.2)
                {
                    BlendPixel(pixels, size, x, y, 245, 248, 255, 255);
                }
            }
        }

        // Handle from (14.5, 14.5) to (21, 21)
        DrawThickSegment(pixels, size, 14.4, 14.4, 21.0, 21.0, 2.2, 0, 0, 0, 210);
        DrawThickSegment(pixels, size, 14.4, 14.4, 21.0, 21.0, 1.25, 245, 248, 255, 255);

        // Minus bar inside lens
        DrawThickSegment(pixels, size, 6.8, 9.5, 12.2, 9.5, 1.35, 0, 0, 0, 200);
        DrawThickSegment(pixels, size, 6.8, 9.5, 12.2, 9.5, 0.75, 255, 255, 255, 255);

        // Vertical bar for '+' when ZoomIn
        if (isZoomIn)
        {
            DrawThickSegment(pixels, size, 9.5, 6.8, 9.5, 12.2, 1.35, 0, 0, 0, 200);
            DrawThickSegment(pixels, size, 9.5, 6.8, 9.5, 12.2, 0.75, 255, 255, 255, 255);
        }

        return CreateBitmap(size, pixels);
    };

    private static Func<WriteableBitmap?> BuildHandBitmap(bool grabbing) => () =>
    {
        const int size = 24;
        var pixels = new byte[size * size * 4];

        if (!grabbing)
        {
            // Open hand: palm + 4 fingers + thumb
            DrawFilledRoundedRect(pixels, size, 7.5, 10.5, 16.5, 19.5, 3.0, outline: true);
            DrawThickSegment(pixels, size, 8.2, 5.5, 8.2, 12.0, 2.0, 0, 0, 0, 210);
            DrawThickSegment(pixels, size, 10.8, 3.8, 10.8, 11.5, 2.0, 0, 0, 0, 210);
            DrawThickSegment(pixels, size, 13.4, 4.4, 13.4, 11.5, 2.0, 0, 0, 0, 210);
            DrawThickSegment(pixels, size, 16.0, 6.2, 16.0, 12.5, 1.9, 0, 0, 0, 210);
            DrawThickSegment(pixels, size, 5.4, 11.2, 8.2, 14.8, 2.1, 0, 0, 0, 210);

            DrawFilledRoundedRect(pixels, size, 8.5, 11.4, 15.6, 18.6, 2.4, outline: false);
            DrawThickSegment(pixels, size, 8.2, 5.5, 8.2, 12.0, 1.05, 245, 248, 255, 255);
            DrawThickSegment(pixels, size, 10.8, 3.8, 10.8, 11.5, 1.05, 245, 248, 255, 255);
            DrawThickSegment(pixels, size, 13.4, 4.4, 13.4, 11.5, 1.05, 245, 248, 255, 255);
            DrawThickSegment(pixels, size, 16.0, 6.2, 16.0, 12.5, 1.0, 245, 248, 255, 255);
            DrawThickSegment(pixels, size, 5.4, 11.2, 8.2, 14.8, 1.1, 245, 248, 255, 255);
        }
        else
        {
            // Grabbing closed fist
            DrawFilledRoundedRect(pixels, size, 6.8, 8.2, 17.4, 18.8, 3.6, outline: true);
            DrawFilledRoundedRect(pixels, size, 7.8, 9.2, 16.4, 17.8, 2.8, outline: false);
            // Subtle knuckle creases
            DrawThickSegment(pixels, size, 9.8, 9.2, 9.8, 12.4, 0.55, 30, 34, 44, 180);
            DrawThickSegment(pixels, size, 12.2, 9.2, 12.2, 12.4, 0.55, 30, 34, 44, 180);
            DrawThickSegment(pixels, size, 14.5, 9.4, 14.5, 12.4, 0.55, 30, 34, 44, 180);
        }

        return CreateBitmap(size, pixels);
    };

    private static WriteableBitmap CreateBitmap(int size, byte[] bgra)
    {
        var bmp = new WriteableBitmap(
            new PixelSize(size, size),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        using var fb = bmp.Lock();
        Marshal.Copy(bgra, 0, fb.Address, bgra.Length);
        return bmp;
    }

    private static void DrawThickSegment(
        byte[] pixels,
        int size,
        double x1,
        double y1,
        double x2,
        double y2,
        double radius,
        byte r,
        byte g,
        byte b,
        byte a)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var lenSq = dx * dx + dy * dy;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var t = lenSq > 1e-6 ? Math.Clamp(((x - x1) * dx + (y - y1) * dy) / lenSq, 0.0, 1.0) : 0.0;
                var px = x1 + t * dx;
                var py = y1 + t * dy;
                var dist = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
                if (dist <= radius + 0.5)
                {
                    var cov = dist <= radius ? 1.0 : Math.Clamp(1.0 - (dist - radius) * 2.0, 0.0, 1.0);
                    BlendPixel(pixels, size, x, y, r, g, b, (byte)(a * cov));
                }
            }
        }
    }

    private static void DrawFilledRoundedRect(
        byte[] pixels,
        int size,
        double left,
        double top,
        double right,
        double bottom,
        double radius,
        bool outline)
    {
        byte r = outline ? (byte)0 : (byte)245;
        byte g = outline ? (byte)0 : (byte)248;
        byte b = outline ? (byte)0 : (byte)255;
        byte a = outline ? (byte)215 : (byte)255;

        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var clampedX = Math.Clamp((double)x, left + radius, right - radius);
                var clampedY = Math.Clamp((double)y, top + radius, bottom - radius);
                var dist = Math.Sqrt((x - clampedX) * (x - clampedX) + (y - clampedY) * (y - clampedY));
                if (dist <= radius + 0.5)
                {
                    var cov = dist <= radius ? 1.0 : Math.Clamp(1.0 - (dist - radius) * 2.0, 0.0, 1.0);
                    BlendPixel(pixels, size, x, y, r, g, b, (byte)(a * cov));
                }
            }
        }
    }

    private static void BlendPixel(byte[] pixels, int size, int x, int y, byte r, byte g, byte b, byte a)
    {
        if (x < 0 || y < 0 || x >= size || y >= size || a == 0)
        {
            return;
        }

        var idx = (y * size + x) * 4;
        var srcA = a / 255.0;
        var dstA = pixels[idx + 3] / 255.0;
        var outA = srcA + dstA * (1.0 - srcA);
        if (outA <= 1e-6)
        {
            return;
        }

        pixels[idx + 0] = (byte)Math.Clamp((b * srcA + pixels[idx + 0] * dstA * (1.0 - srcA)) / outA, 0, 255);
        pixels[idx + 1] = (byte)Math.Clamp((g * srcA + pixels[idx + 1] * dstA * (1.0 - srcA)) / outA, 0, 255);
        pixels[idx + 2] = (byte)Math.Clamp((r * srcA + pixels[idx + 2] * dstA * (1.0 - srcA)) / outA, 0, 255);
        pixels[idx + 3] = (byte)Math.Clamp(outA * 255.0, 0, 255);
    }
}
