using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DiscImageStudio.Cd;

namespace DiscImageStudio.Wizard;

/// <summary>
/// Places the user's picture on the disc canvas (a square whose half-width is
/// <see cref="CdDiscParameters.StandardImageOuterRadiusMm"/>) and draws the live preview.
/// </summary>
internal static class WizardArtwork
{
    internal const int CompositeSize = 2400;

    internal static BitmapSource Load(string path)
    {
        BitmapImage image = new();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri(path, UriKind.Absolute);
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>Picture scaled to cover the disc (scale 1), rotated, on a white (unburned-looking) canvas.</summary>
    /// <param name="offsetX">Horizontal shift of the picture, as a fraction of the disc width (positive to the right).</param>
    /// <param name="offsetY">Vertical shift of the picture, as a fraction of the disc width (positive downward).</param>
    internal static BitmapSource Compose(BitmapSource? picture, double scale, double rotationDegrees, double offsetX,
        double offsetY, int size)
    {
        DrawingVisual visual = new();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, size, size));
            if (picture is not null)
            {
                double cover = size / Math.Min(picture.PixelWidth, (double)picture.PixelHeight);
                double width = picture.PixelWidth * cover * scale, height = picture.PixelHeight * cover * scale;
                context.PushTransform(new TranslateTransform(offsetX * size, offsetY * size));
                context.PushTransform(new RotateTransform(rotationDegrees, size / 2.0, size / 2.0));
                context.DrawImage(picture, new Rect((size - width) / 2, (size - height) / 2, width, height));
                context.Pop();
                context.Pop();
            }
        }
        RenderTargetBitmap bitmap = new(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        FormatConvertedBitmap gray = new(bitmap, PixelFormats.Gray8, null, 0);
        gray.Freeze();
        return gray;
    }

    internal static string SaveComposite(BitmapSource composite)
    {
        string directory = Path.Combine(Path.GetTempPath(), "CdStudio");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"tapa-{Guid.NewGuid():N}.png");
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(composite));
        using FileStream file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    /// <summary>
    /// What the data side should look like: the picture inside the drawable ring, the file area
    /// tinted, and everything outside the written area dimmed.
    /// </summary>
    internal static ImageSource RenderPreview(BitmapSource composite, CdDiscParameters disc,
        IReadOnlyList<(double InnerMm, double OuterMm)> fileRings, double brightness)
    {
        const int size = 520;
        double mmToPx = size / 2.0 / CdDiscParameters.StandardImageOuterRadiusMm;
        Point center = new(size / 2.0, size / 2.0);
        double outer = disc.OutputOuterRadiusMm * mmToPx, inner = disc.InnerRadiusMm * mmToPx;
        DrawingVisual visual = new();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x33)), null, new Rect(0, 0, size, size));
            context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xC9, 0xCD, 0xD3)), null, center, 60 * mmToPx, 60 * mmToPx);
            Geometry ring = new CombinedGeometry(GeometryCombineMode.Exclude,
                new EllipseGeometry(center, outer, outer), new EllipseGeometry(center, inner, inner));
            context.PushClip(ring);
            context.DrawImage(composite, new Rect(0, 0, size, size));
            if (brightness != 0)
            {
                byte alpha = (byte)Math.Min(160, Math.Abs(brightness) * 2.5);
                context.DrawRectangle(new SolidColorBrush(brightness > 0
                    ? Color.FromArgb(alpha, 255, 255, 255) : Color.FromArgb(alpha, 0, 0, 0)), null, new Rect(0, 0, size, size));
            }
            foreach ((double a, double b) in fileRings)
            {
                if (b <= a) continue;
                Geometry files = new CombinedGeometry(GeometryCombineMode.Exclude,
                    new EllipseGeometry(center, b * mmToPx, b * mmToPx), new EllipseGeometry(center, a * mmToPx, a * mmToPx));
                context.DrawGeometry(new SolidColorBrush(Color.FromArgb(200, 0x3D, 0x7E, 0xD8)), null, files);
            }
            context.Pop();
            Pen edge = new(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), 1);
            context.DrawEllipse(null, edge, center, outer, outer);
            context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xE4, 0xE7, 0xEB)), edge, center, 22 * mmToPx, 22 * mmToPx);
            context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x33)), null, center, 7.5 * mmToPx, 7.5 * mmToPx);
        }
        RenderTargetBitmap bitmap = new(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
