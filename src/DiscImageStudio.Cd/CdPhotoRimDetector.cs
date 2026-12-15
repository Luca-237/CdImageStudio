namespace DiscImageStudio.Cd;

/// <summary>What the automatic search for the disc edge found.</summary>
/// <param name="Found">True when the edge is clear enough to measure with it.</param>
/// <param name="Points">Points on the edge, in photo pixels (empty when nothing was found).</param>
/// <param name="Coverage">Share of the directions around the disc where the edge was seen (0..1).</param>
/// <param name="RmsPixels">How far the points are from the fitted ellipse, in pixels.</param>
/// <param name="Message">What to tell the user.</param>
public sealed record CdRimDetection(bool Found, IReadOnlyList<CdPhotoPoint> Points, double Coverage, double RmsPixels, string Message);

public static partial class CdPhotoAnalyzer
{
    private const int RimRays = 360;

    /// <summary>
    /// Finds the outer edge of the disc without help. The disc is told from the background on a small copy of the
    /// photo (the largest region on one side of the brightness threshold); along rays from its centre the edge is
    /// where the brightness drops the most, read to a fraction of a pixel. An ellipse is fitted through the edge
    /// points leaving out the ones that do not agree (a finger, a shadow, a reflection on the edge), and the
    /// search is repeated close to that ellipse. When the edge is not clear the user marks it by hand.
    /// </summary>
    public static CdRimDetection DetectRim(CdPhotoImage photo)
    {
        ArgumentNullException.ThrowIfNull(photo);
        if (FindDiscRegion(photo) is not { } region)
            return RimMiss("No se encontró el disco en la foto. Marcá el borde a mano.");
        (double cx, double cy, double rx, double ry, int sign) = region;

        // First pass: wide window around the region's outline.
        List<CdPhotoPoint> edge = [];
        for (int k = 0; k < RimRays; k++)
        {
            double a = 2 * Math.PI * k / RimRays, dx = Math.Cos(a), dy = Math.Sin(a);
            double reach = 1.0 / Math.Sqrt((dx * dx / (rx * rx)) + (dy * dy / (ry * ry)));
            if (EdgeAlong(photo, cx, cy, dx, dy, 0.85 * reach, 1.12 * reach, sign) is { } p) edge.Add(p);
        }
        if (edge.Count < RimRays / 4) return RimMiss("No se ve bien el borde del disco. Marcalo a mano.");
        if (FitRimRobust(edge, 4.0) is not { } first)
            return RimMiss("El borde del disco no forma un óvalo claro. Marcalo a mano.");

        // Second pass: narrow window around the fitted ellipse, from its own centre.
        Frame frame = first.Frame;
        List<CdPhotoPoint> refined = [];
        for (int k = 0; k < RimRays; k++)
        {
            double a = 2 * Math.PI * k / RimRays;
            (double ex, double ey) = frame.ToPixel(DiscRadiusMm * Math.Cos(a), DiscRadiusMm * Math.Sin(a));
            double dx = ex - frame.Cx, dy = ey - frame.Cy, length = Math.Sqrt((dx * dx) + (dy * dy));
            if (length < 1) continue;
            if (EdgeAlong(photo, frame.Cx, frame.Cy, dx / length, dy / length, 0.96 * length, 1.04 * length, sign) is { } p)
                refined.Add(p);
        }
        if (FitRimRobust(refined, 1.5) is not { } fit)
            return RimMiss("El borde del disco no forma un óvalo claro. Marcalo a mano.");

        double coverage = fit.Inliers.Count / (double)RimRays;
        (double minor, double major) = AxisLengths(fit.Frame);
        Trace?.Invoke(FormattableString.Invariant(
            $"rim: {fit.Inliers.Count} of {refined.Count} edge points, rms {fit.Rms:F2} px, axes {minor:F0}/{major:F0} px"));
        if (minor < 0.25 * Math.Min(photo.Width, photo.Height) || minor < 0.6 * major)
            return RimMiss("Lo que parece el borde no tiene forma de disco. Marcalo a mano.");
        // Spread over the whole edge, at most one point every 4 degrees, so the outline can be drawn and checked.
        List<CdPhotoPoint> points = fit.Inliers.Where((_, i) => i % Math.Max(1, fit.Inliers.Count / 90) == 0).ToList();
        if (coverage < 0.5 || fit.Rms > 2.5)
            return new CdRimDetection(false, points, coverage, fit.Rms,
                "El borde se ve solo en parte (sombra, dedo o reflejo). Revisá la línea verde y, si no sigue el borde, marcalo a mano.");
        return new CdRimDetection(true, points, coverage, fit.Rms,
            "Borde encontrado solo. Revisá que la línea verde siga el borde del disco; si no, marcalo a mano.");
    }

    private static CdRimDetection RimMiss(string message) => new(false, [], 0, double.NaN, message);

    private static (double Minor, double Major) AxisLengths(Frame frame)
    {
        // Lengths of the images of two radii at right angles, searched over the angle.
        double min = double.MaxValue, max = 0;
        for (int k = 0; k < 180; k++)
        {
            double a = Math.PI * k / 180;
            (double x, double y) = frame.ToPixel(DiscRadiusMm * Math.Cos(a), DiscRadiusMm * Math.Sin(a));
            double length = Math.Sqrt(((x - frame.Cx) * (x - frame.Cx)) + ((y - frame.Cy) * (y - frame.Cy)));
            min = Math.Min(min, length);
            max = Math.Max(max, length);
        }
        return (min, max);
    }

    /// <summary>
    /// The disc on a small copy of the photo: centre and half sizes of the largest region on one side of the
    /// brightness threshold, and +1 when the disc is brighter than what surrounds it (-1 when darker).
    /// </summary>
    private static (double Cx, double Cy, double Rx, double Ry, int Sign)? FindDiscRegion(CdPhotoImage photo)
    {
        int factor = Math.Max(1, (int)Math.Ceiling(Math.Max(photo.Width, photo.Height) / 400.0));
        int w = photo.Width / factor, h = photo.Height / factor;
        float[] small = new float[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double sum = 0;
                for (int j = 0; j < factor; j++)
                    for (int i = 0; i < factor; i++) sum += photo.Gray[(((y * factor) + j) * photo.Width) + (x * factor) + i];
                small[(y * w) + x] = (float)(sum / (factor * factor));
            }
        double threshold = Otsu(small);
        (double, double, double, double, int)? best = null;
        double bestScore = 0;
        foreach (int sign in new[] { 1, -1 })
        {
            if (LargestRegion(small, w, h, v => sign * (v - threshold) > 0) is not { } r) continue;
            (int minX, int minY, int maxX, int maxY, int count) = r;
            double rx = (maxX - minX + 1) / 2.0, ry = (maxY - minY + 1) / 2.0;
            // A disc fills most of its bounding box (pi/4 of it, less the hole), and is not the background frame.
            double fill = count / (4.0 * rx * ry);
            bool touchesAll = minX == 0 && minY == 0 && maxX == w - 1 && maxY == h - 1;
            if (fill < 0.55 || fill > 0.9 || touchesAll || Math.Min(rx, ry) < 0.2 * Math.Min(w, h)) continue;
            double score = count * (1 - Math.Abs(fill - 0.76));
            if (score > bestScore)
            {
                bestScore = score;
                best = (((minX + maxX + 1) / 2.0 * factor) - 0.5, ((minY + maxY + 1) / 2.0 * factor) - 0.5, rx * factor, ry * factor, sign);
            }
        }
        return best;
    }

    private static double Otsu(float[] values)
    {
        int[] histogram = new int[256];
        foreach (float v in values) histogram[Math.Clamp((int)(v * 255), 0, 255)]++;
        double total = values.Length, sumAll = 0;
        for (int i = 0; i < 256; i++) sumAll += i * histogram[i];
        double sumBelow = 0, countBelow = 0, best = -1;
        int bestIndex = 128;
        for (int i = 0; i < 256; i++)
        {
            countBelow += histogram[i];
            if (countBelow == 0 || countBelow == total) continue;
            sumBelow += i * histogram[i];
            double m0 = sumBelow / countBelow, m1 = (sumAll - sumBelow) / (total - countBelow);
            double between = countBelow * (total - countBelow) * (m0 - m1) * (m0 - m1);
            if (between > best)
            {
                best = between;
                bestIndex = i;
            }
        }
        return (bestIndex + 0.5) / 255.0;
    }

    private static (int MinX, int MinY, int MaxX, int MaxY, int Count)? LargestRegion(float[] image, int w, int h, Func<float, bool> inside)
    {
        int[] label = new int[w * h];
        (int, int, int, int, int)? best = null;
        int bestCount = 0, next = 0;
        Stack<int> stack = new();
        for (int start = 0; start < image.Length; start++)
        {
            if (label[start] != 0 || !inside(image[start])) continue;
            next++;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0, count = 0;
            label[start] = next;
            stack.Push(start);
            while (stack.Count > 0)
            {
                int p = stack.Pop(), x = p % w, y = p / w;
                count++;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                if (x > 0) Visit(p - 1);
                if (x < w - 1) Visit(p + 1);
                if (y > 0) Visit(p - w);
                if (y < h - 1) Visit(p + w);
            }
            if (count > bestCount)
            {
                bestCount = count;
                best = (minX, minY, maxX, maxY, count);
            }
        }
        return best;

        void Visit(int q)
        {
            if (label[q] != 0 || !inside(image[q])) return;
            label[q] = next;
            stack.Push(q);
        }
    }

    /// <summary>
    /// The strongest drop in brightness (rise, for a disc darker than the background) along a ray, between two
    /// distances from (cx, cy), to a fraction of a pixel. Null when the ray leaves the photo or shows no edge.
    /// </summary>
    private static CdPhotoPoint? EdgeAlong(CdPhotoImage photo, double cx, double cy, double dx, double dy, double from, double to, int sign)
    {
        const double step = 0.5;
        int n = (int)Math.Ceiling((to - from) / step) + 1;
        if (n < 8) return null;
        double[] profile = new double[n];
        double px = -dy, py = dx;
        for (int i = 0; i < n; i++)
        {
            double d = from + (i * step), x = cx + (dx * d), y = cy + (dy * d);
            // A little across the ray as well, so a single noisy pixel does not make an edge.
            double sum = 0;
            int used = 0;
            for (int j = -2; j <= 2; j++)
            {
                double v = photo.Sample(x + (px * j), y + (py * j));
                if (double.IsNaN(v)) continue;
                sum += v;
                used++;
            }
            if (used < 3) return null;
            profile[i] = sum / used;
        }
        // Derivative of a smoothed profile (sigma 1 pixel = 2 samples).
        double[] smooth = new double[n];
        for (int i = 0; i < n; i++)
        {
            double s = 0, wsum = 0;
            for (int k = -5; k <= 5; k++)
            {
                int j = Math.Clamp(i + k, 0, n - 1);
                double wgt = Math.Exp(-(k * k) / 8.0);
                s += wgt * profile[j];
                wsum += wgt;
            }
            smooth[i] = s / wsum;
        }
        int bestIndex = -1;
        double best = 0;
        double[] slope = new double[n];
        for (int i = 1; i + 1 < n; i++)
        {
            slope[i] = -sign * (smooth[i + 1] - smooth[i - 1]) / 2;
            if (slope[i] > best)
            {
                best = slope[i];
                bestIndex = i;
            }
        }
        if (bestIndex < 2 || bestIndex > n - 3) return null;
        // The drop has to be a real step: most of the difference between the two sides.
        double inside = smooth[Math.Max(0, bestIndex - 6)], outside = smooth[Math.Min(n - 1, bestIndex + 6)];
        if (sign * (inside - outside) < 0.04) return null;
        double l = slope[bestIndex - 1], c = slope[bestIndex], r = slope[bestIndex + 1];
        double denominator = l - (2 * c) + r;
        double offset = denominator < 0 ? Math.Clamp(0.5 * (l - r) / denominator, -0.5, 0.5) : 0;
        double distance = from + ((bestIndex + offset) * step);
        return new CdPhotoPoint(cx + (dx * distance), cy + (dy * distance));
    }

    private sealed record RimFit(Frame Frame, List<CdPhotoPoint> Inliers, double Rms);

    /// <summary>
    /// Ellipse through the points that agree: many tries with 5 random points, keeping the ellipse most points
    /// are near (within <paramref name="tolerance"/> pixels), then fitted again through all of those.
    /// </summary>
    private static RimFit? FitRimRobust(List<CdPhotoPoint> points, double tolerance)
    {
        if (points.Count < 12) return null;
        Random random = new(12345);
        List<CdPhotoPoint>? bestInliers = null;
        for (int attempt = 0; attempt < 400; attempt++)
        {
            List<CdPhotoPoint> sample = [];
            // Spread around the disc: one from each fifth of the list (the points are ordered by angle).
            for (int part = 0; part < 5; part++)
            {
                int from = part * points.Count / 5, to = (part + 1) * points.Count / 5;
                sample.Add(points[random.Next(from, Math.Max(from + 1, to))]);
            }
            Frame frame;
            try
            {
                frame = Frame.FromRim(sample);
            }
            catch (ArgumentException)
            {
                continue;
            }
            List<CdPhotoPoint> inliers = points.Where(p => RimDistance(frame, p) < tolerance).ToList();
            if (bestInliers is null || inliers.Count > bestInliers.Count) bestInliers = inliers;
        }
        if (bestInliers is null || bestInliers.Count < 12) return null;
        // Refit and re-select twice: the final ellipse uses every point close to it.
        List<CdPhotoPoint> used = bestInliers;
        Frame fitted;
        try
        {
            fitted = Frame.FromRim(used);
            for (int pass = 0; pass < 2; pass++)
            {
                List<CdPhotoPoint> close = points.Where(p => RimDistance(fitted, p) < tolerance).ToList();
                if (close.Count < 12) break;
                used = close;
                fitted = Frame.FromRim(used);
            }
        }
        catch (ArgumentException)
        {
            return null;
        }
        double rms = Math.Sqrt(used.Average(p => RimDistance(fitted, p) * RimDistance(fitted, p)));
        return new RimFit(fitted, used, rms);
    }

    /// <summary>Distance in pixels from a point to the ellipse of the rim, measured along the radius.</summary>
    private static double RimDistance(Frame frame, CdPhotoPoint p)
    {
        (double u, double v) = frame.FromPixel(p.X, p.Y);
        double radius = Math.Sqrt((u * u) + (v * v));
        return Math.Abs(radius - DiscRadiusMm) / frame.MillimetresPerPixel;
    }
}
