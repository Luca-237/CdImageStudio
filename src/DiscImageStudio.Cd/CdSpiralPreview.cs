namespace DiscImageStudio.Cd;

/// <summary>
/// Draws how a calibration disc looks once burned on a disc whose real track is (t0, t1): each point takes
/// the byte of the track that passes there. Used for the examples the wizard shows next to each step.
/// </summary>
public static class CdSpiralPreview
{
    /// <summary>Grayscale pixels, row by row, of a <paramref name="size"/>-pixel square showing the whole disc.</summary>
    /// <param name="halfWidthMm">Half the width of the square, from the disc centre (the disc edge is at 60 mm).</param>
    /// <param name="background">Brightness outside the disc and in the hole.</param>
    public static byte[] Render(ICdCalibrationDisc plan, double t0, double t1, int size, int supersample = 3,
        double halfWidthMm = 60.5, byte background = 250)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (size < 16) throw new ArgumentOutOfRangeException(nameof(size));
        double length = CdSpiralPlan.TrackLengthMm(plan.Record.Sectors);
        double range = (t1 * t1) - (t0 * t0);
        long geometryBytes = plan.Nominal.GeometryBytes, totalBytes = plan.Nominal.TotalBytes;
        double millimetresPerPixel = 2 * halfWidthMm / size;
        byte[] pixels = new byte[size * size];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                double sum = 0;
                for (int sy = 0; sy < supersample; sy++)
                    for (int sx = 0; sx < supersample; sx++)
                    {
                        double u = ((x + ((sx + 0.5) / supersample)) * millimetresPerPixel) - halfWidthMm;
                        double v = ((y + ((sy + 0.5) / supersample)) * millimetresPerPixel) - halfWidthMm;
                        sum += Shade(u, v);
                    }
                pixels[(y * size) + x] = (byte)Math.Clamp(sum / (supersample * supersample), 0, 255);
            }
        });
        return pixels;

        double Shade(double u, double v)
        {
            double r = Math.Sqrt((u * u) + (v * v));
            if (r > 60 || r < 7.5) return background;
            if (r < 22) return 205;
            double progress = ((r * r) - (t0 * t0)) / range;
            double trackAngle = 2.0 * length * (r - t0) / range;
            progress += Math.IEEERemainder(Math.Atan2(v, u) - trackAngle, 2 * Math.PI) * r / length;
            long position = (long)(progress * geometryBytes);
            if (position < 0 || position >= totalBytes) return 190;
            return 70 + (110 * plan.SampleGray(position) / 255.0);
        }
    }
}
