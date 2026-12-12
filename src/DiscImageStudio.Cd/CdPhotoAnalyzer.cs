using System.Numerics;

namespace DiscImageStudio.Cd;

/// <summary>A grayscale photo: brightness 0..1, row by row.</summary>
public sealed class CdPhotoImage
{
    public CdPhotoImage(int width, int height, float[] gray)
    {
        ArgumentNullException.ThrowIfNull(gray);
        if (width < 64 || height < 64) throw new ArgumentException("The photo is too small.");
        if (gray.Length != checked(width * height)) throw new ArgumentException("Pixel count does not match the size.");
        Width = width;
        Height = height;
        Gray = gray;
    }

    public int Width { get; }

    public int Height { get; }

    public float[] Gray { get; }

    /// <summary>Bilinear brightness; NaN outside the photo.</summary>
    public double Sample(double x, double y)
    {
        if (x < 0 || y < 0 || x > Width - 1.001 || y > Height - 1.001) return double.NaN;
        int ix = (int)x, iy = (int)y;
        double fx = x - ix, fy = y - iy;
        int i = (iy * Width) + ix;
        double top = Gray[i] + ((Gray[i + 1] - Gray[i]) * fx);
        double bottom = Gray[i + Width] + ((Gray[i + Width + 1] - Gray[i + Width]) * fx);
        return top + ((bottom - top) * fy);
    }
}

public readonly record struct CdPhotoPoint(double X, double Y);

/// <summary>What one calibration photo says.</summary>
public sealed record CdPhotoResult(
    bool Success,
    double InnerRadiusMm,
    double OuterRadiusMm,
    string Message,
    bool Mirrored,
    double InnerCoverage,
    double OuterCoverage,
    double MeasuredTwistDegrees,
    double UncertaintyDegrees,
    bool PreciseFit,
    double ResidualRms);

/// <summary>
/// Reads the photo of a <see cref="CdSpiralPlan"/> disc. The user marks a few points of the disc's outer edge;
/// the edge gives an ellipse, which maps the photo back to a flat disc. Around every radius the brightness is
/// reduced to its first two angular harmonics: the angle of the first one is where the half-moon points at
/// that radius, the second one tells a mirrored photo. How that angle changes with radius is compared with
/// what each candidate track geometry would give.
/// </summary>
public static class CdPhotoAnalyzer
{
    public const double DiscRadiusMm = 60.0;

    /// <summary>Development aid: receives the measured samples.</summary>
    internal static Action<string>? Trace { get; set; }

    /// <summary>Development aid: the true track, so the trace can show the expected rate.</summary>
    internal static (double R0, double R1)? TraceTruth { get; set; }
    private const int AngleSteps = 4096;

    /// <summary>Range searched by a round 1 photo.</summary>
    private const double MinInner = 24.2, MaxInner = 25.9, MinOuter = 57.0, MaxOuter = 58.9;

    public static CdPhotoResult Analyze(CdSpiralPlan plan, CdPhotoImage photo, IReadOnlyList<CdPhotoPoint> rim)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(photo);
        ArgumentNullException.ThrowIfNull(rim);
        Frame frame = Frame.FromRim(rim);
        if (frame.MillimetresPerPixel > 0.12)
            return Fail(plan, "La foto tiene poca resolución: el disco tiene que ocupar casi toda la foto.");

        double step = 0.5 * frame.MillimetresPerPixel;
        double start = CdSpiralPlan.InnerZoneStartMm - 0.6, end = plan.OuterEndMm + 0.6;
        CentreCurve centres = CentreCurve.Measure(plan, photo, frame, start, end, step * 4);
        // The rim gives the scale only to the tolerance of the disc diameter (0.5 %). On a fine disc the end of the
        // drawing sits where the guess says, within micrometres, and the inverted rings need the radius that precise.
        List<(double Guide, double Seen)> guides = FindGuides(plan, photo, frame, centres, step);
        double scale = 1.0;
        if (!plan.IsSearch)
        {
            scale = GuideScale(guides) ?? 1.0;
            Trace?.Invoke(FormattableString.Invariant($"scale {scale:F5} ({guides.Count} guide circles)"));
        }
        Harmonics h = Harmonics.Empty(start, end, step);
        for (double from = start; from < end; from += 0.5)
        {
            (double du, double dv) = centres.At(from + 0.25);
            h.Fill(photo, frame.Shift(du, dv).Scaled(scale), from, Math.Min(end + step, from + 0.5), AngleSteps);
        }
        // A guide circle is a sharp dark line: the smallest error in its centre turns it into a strong first
        // harmonic that does not wind. The half-moon is measured between them.
        foreach ((double _, double seen) in guides)
            h.Mask((seen / scale) - GuideMaskMm, (seen / scale) + GuideMaskMm);

        return plan.IsSearch ? AnalyzeSearch(plan, h) : AnalyzeFine(plan, h);
    }

    /// <summary>
    /// The disc edge (and the hole) as the marked points place them, for drawing over the photo; empty when the
    /// points do not form an ellipse.
    /// </summary>
    public static IReadOnlyList<CdPhotoPoint> RimOutline(IReadOnlyList<CdPhotoPoint> rim, int count = 160)
    {
        ArgumentNullException.ThrowIfNull(rim);
        try
        {
            Frame frame = Frame.FromRim(rim);
            List<CdPhotoPoint> outline = [];
            for (int i = 0; i <= count; i++)
            {
                double a = 2.0 * Math.PI * i / count;
                (double x, double y) = frame.ToPixel(DiscRadiusMm * Math.Cos(a), DiscRadiusMm * Math.Sin(a));
                outline.Add(new CdPhotoPoint(x, y));
            }
            return outline;
        }
        catch (ArgumentException)
        {
            return [];
        }
    }

    // ---------------------------------------------------------------- round 1

    private static CdPhotoResult AnalyzeSearch(CdSpiralPlan plan, Harmonics h)
    {
        (double, double)[] regions =
        [
            (CdSpiralPlan.InnerZoneStartMm + 0.7, CdSpiralPlan.InnerZoneEndMm - 0.7),
            (CdSpiralPlan.OuterZoneStartMm + 0.7, plan.OuterEndMm - 0.7),
        ];
        Complex[] y1 = h.Masked(HighPass(h.Z1, (int)Math.Round(0.5 / h.Step)));
        Complex[] y2 = h.Masked(HighPass(h.Z2, (int)Math.Round(0.5 / h.Step)));
        List<RateSample> samples = MeasureRates(y1, h, regions, windowMm: 0.4, everyMm: 0.15);
        Orientation orientation = Orient(y1, y2, h, samples.Select(x => (x.Radius - 0.2, x.Radius + 0.2)));
        if (orientation.Mirrored) samples = samples.Select(x => x with { Rate = -x.Rate }).ToList();
        double innerCoverage = Coverage(samples, regions[0]), outerCoverage = Coverage(samples, regions[1]);
        if (innerCoverage < 0.04 || outerCoverage < 0.04)
            return Fail(plan, innerCoverage < 0.04 && outerCoverage < 0.04
                    ? "No se ve el dibujo en la foto. Probá con otra luz (de costado, sin reflejos fuertes) y que el disco ocupe casi toda la foto."
                    : $"No se ve el remolino de la zona de {(innerCoverage < 0.04 ? "adentro" : "afuera")}. Probá otra foto con otra luz.",
                orientation.Mirrored, innerCoverage, outerCoverage);

        RateModel model = new(plan);
        if (Trace is { } trace)
            foreach (RateSample s in samples)
                trace(FormattableString.Invariant($"rate r={s.Radius:F3} meas={s.Rate:F3} w={s.Weight:F2} truth={(TraceTruth is { } t ? model.Predict(s.Radius, t.R0, t.R1) : double.NaN):F3}"));
        (double r0, double r1, double cost) = model.GridSearch(samples, MinInner, MaxInner, MinOuter, MaxOuter, 0.01);
        (r0, r1, double rms, double[,] covariance) = model.Refine(samples, r0, r1);
        double uncertainty = TwistUncertainty(plan, r0, r1, covariance);
        bool edge = r0 <= MinInner + 0.02 || r0 >= MaxInner - 0.02 || r1 <= MinOuter + 0.02 || r1 >= MaxOuter - 0.02;
        if (edge || rms > 3.0)
            return Fail(plan, "La foto no da una medida coherente. Sacá otra con el disco bien de frente y marcá el borde con cuidado.",
                orientation.Mirrored, innerCoverage, outerCoverage);
        return new CdPhotoResult(true, r0, r1, "Medido.", orientation.Mirrored, innerCoverage, outerCoverage,
            Twist(plan, r0, r1), uncertainty, PreciseFit: false, rms);
    }

    // ---------------------------------------------------------------- rounds 2 and later

    private static CdPhotoResult AnalyzeFine(CdSpiralPlan plan, Harmonics h)
    {
        (double, double) region = (CdSpiralPlan.InnerZoneStartMm + 0.4, plan.OuterEndMm - 0.4);
        int pair = (int)Math.Round(2.0 * CdSpiralPlan.FlipWidthMm / h.Step);
        // Reflections and glare change slowly with the radius: taken out over a pair of rings, they leave the
        // half-moon, whose sign the rings alternate. Undoing that sign leaves a smooth signal that is averaged
        // over a quarter of a millimetre only, so a disc still tens of micrometres off (a fast swirl) keeps it.
        Complex[] z1 = h.Masked(HighPass(h.Z1, pair / 2)), z2 = h.Masked(HighPass(h.Z2, pair / 2));
        Complex[] w1 = new Complex[h.Count], w2 = new Complex[h.Count];
        for (int i = 0; i < h.Count; i++)
        {
            int sign = plan.FlipSign(h.Radius(i));
            w1[i] = sign * z1[i];
            w2[i] = sign * z2[i];
        }
        int quarter = Math.Max(1, (int)Math.Round(0.25 / h.Step));
        Complex[] s1 = Smooth(w1, quarter), s2 = Smooth(w2, quarter);
        Orientation orientation = Orient(s1, s2, h, [region]);
        if (orientation.Mirrored)
            for (int i = 0; i < s1.Length; i++) s1[i] = Complex.Conjugate(s1[i]);

        List<PhaseSample> phases = UnwrapPhases(s1, h, region, everyMm: 0.05);
        double coverage = phases.Count * 0.05 / (region.Item2 - region.Item1);
        PhaseModel model = new(plan);
        if (coverage >= 0.6 && model.Fit(phases, plan.Record.InnerRadiusMm, plan.Record.OuterRadiusMm) is { } fit
            && fit.Rms < 0.35)
        {
            double uncertainty = TwistUncertainty(plan, fit.R0, fit.R1, fit.Covariance);
            return new CdPhotoResult(true, fit.R0, fit.R1, "Medido.", orientation.Mirrored, coverage, coverage,
                Twist(plan, fit.R0, fit.R1), uncertainty, PreciseFit: true, fit.Rms);
        }

        // Too twisted for the inverted rings to work: measure how fast it winds, as on a round 1 disc.
        Complex[] y1 = h.Masked(HighPass(h.Z1, (int)Math.Round(0.5 / h.Step)));
        List<RateSample> samples = MeasureRates(y1, h, [region], windowMm: 0.4, everyMm: 0.15);
        if (orientation.Mirrored) samples = samples.Select(x => x with { Rate = -x.Rate }).ToList();
        double rateCoverage = Coverage(samples, region);
        if (rateCoverage < 0.08)
            return Fail(plan, "No se ve el dibujo en la foto. Probá con otra luz (de costado, sin reflejos fuertes) y que el disco ocupe casi toda la foto.",
                orientation.Mirrored, coverage, coverage);
        RateModel rates = new(plan);
        double g0 = plan.Record.InnerRadiusMm, g1 = plan.Record.OuterRadiusMm;
        (double r0, double r1, _) = rates.GridSearch(samples, g0 - 0.15, g0 + 0.15, g1 - 0.15, g1 + 0.15, 0.002);
        (r0, r1, double rms, double[,] covariance) = rates.Refine(samples, r0, r1);
        if (rms > 3.0)
            return Fail(plan, "La foto no da una medida coherente. Sacá otra con el disco bien de frente y marcá el borde con cuidado.",
                orientation.Mirrored, coverage, coverage);
        return new CdPhotoResult(true, r0, r1, "Medido (aproximado).", orientation.Mirrored, rateCoverage, rateCoverage,
            Twist(plan, r0, r1), TwistUncertainty(plan, r0, r1, covariance), PreciseFit: false, rms);
    }

    private static CdPhotoResult Fail(CdSpiralPlan plan, string message, bool mirrored = false, double inner = 0, double outer = 0) =>
        new(false, plan.Record.InnerRadiusMm, plan.Record.OuterRadiusMm, message, mirrored, inner, outer, 0, double.PositiveInfinity,
            false, double.NaN);

    // ---------------------------------------------------------------- twist

    /// <summary>
    /// Twist, in degrees, between 26 and 57.5 mm of a picture drawn with the plan's guess on a disc whose
    /// track has the given radii.
    /// </summary>
    public static double Twist(CdSpiralPlan plan, double r0, double r1)
    {
        CdRulerRecord g = plan.Record;
        return TwistBetween(g.InnerRadiusMm, g.OuterRadiusMm, r0, r1, g.Sectors);
    }

    /// <summary>Twist in degrees between 26 and 57.5 mm when (r0, r1) is drawn on a disc that is (t0, t1).</summary>
    public static double TwistBetween(double r0, double r1, double t0, double t1, long sectors)
    {
        double length = CdSpiralPlan.TrackLengthMm(sectors);
        double Mismatch(double radius)
        {
            double p = ((radius * radius) - (t0 * t0)) / ((t1 * t1) - (t0 * t0));
            double drawn = Math.Sqrt((r0 * r0) + (p * ((r1 * r1) - (r0 * r0))));
            return (2.0 * length * (drawn - r0) / ((r1 * r1) - (r0 * r0))) - (2.0 * length * (radius - t0) / ((t1 * t1) - (t0 * t0)));
        }
        return Math.Abs(Mismatch(57.5) - Mismatch(26.0)) * 180.0 / Math.PI;
    }

    private static double TwistUncertainty(CdSpiralPlan plan, double r0, double r1, double[,] covariance)
    {
        const double h = 1e-6;
        CdRulerRecord g = plan.Record;
        double Signed(double a, double b)
        {
            double length = CdSpiralPlan.TrackLengthMm(g.Sectors);
            double At(double radius)
            {
                return 2.0 * length * (radius - a) / ((b * b) - (a * a));
            }
            return At(57.5) - At(26.0);
        }
        double d0 = (Signed(r0 + h, r1) - Signed(r0 - h, r1)) / (2 * h);
        double d1 = (Signed(r0, r1 + h) - Signed(r0, r1 - h)) / (2 * h);
        double variance = (d0 * d0 * covariance[0, 0]) + (2 * d0 * d1 * covariance[0, 1]) + (d1 * d1 * covariance[1, 1]);
        return Math.Sqrt(Math.Max(0, variance)) * 180.0 / Math.PI;
    }

    // ---------------------------------------------------------------- signal processing

    private static Complex[] HighPass(Complex[] z, int half)
    {
        Complex[] mean = Smooth(z, half);
        Complex[] result = new Complex[z.Length];
        for (int i = 0; i < z.Length; i++) result[i] = z[i] - mean[i];
        return result;
    }

    /// <summary>Centred moving average over 2*half+1 samples (fewer at the ends).</summary>
    private static Complex[] Smooth(Complex[] z, int half)
    {
        Complex[] prefix = new Complex[z.Length + 1];
        for (int i = 0; i < z.Length; i++) prefix[i + 1] = prefix[i] + z[i];
        Complex[] result = new Complex[z.Length];
        for (int i = 0; i < z.Length; i++)
        {
            int a = Math.Max(0, i - half), b = Math.Min(z.Length, i + half + 1);
            result[i] = (prefix[b] - prefix[a]) / (b - a);
        }
        return result;
    }

    private readonly record struct Orientation(bool Mirrored, bool Inverted);

    /// <summary>
    /// The half-moon has a known relation between its first and second harmonic. Rotating the photo keeps it,
    /// mirroring negates it, and a burn that looks lighter instead of darker adds half a turn.
    /// </summary>
    private static Orientation Orient(Complex[] y1, Complex[] y2, Harmonics h, IEnumerable<(double, double)> regions)
    {
        Complex sum = Complex.Zero;
        foreach ((double from, double to) in regions)
            for (int i = h.Index(from); i <= h.Index(to); i++)
            {
                double m = y1[i].Magnitude;
                if (m > 0) sum += y2[i] * Complex.Conjugate(y1[i] * y1[i]) / m;
            }
        double measured = sum.Phase, expected = PatternInvariant;
        double best = double.MaxValue;
        Orientation result = default;
        foreach (bool mirrored in new[] { false, true })
            foreach (bool inverted in new[] { false, true })
            {
                double target = (mirrored ? -expected : expected) + (inverted ? Math.PI : 0);
                double distance = Math.Abs(Wrap(measured - target));
                if (distance < best)
                {
                    best = distance;
                    result = new Orientation(mirrored, inverted);
                }
            }
        return result;
    }

    /// <summary>arg(c2 * conj(c1)^2) of the half-moon's angular profile (light = 1).</summary>
    internal static double PatternInvariant { get; } = ComputeInvariant();

    private static double ComputeInvariant()
    {
        const int n = 1 << 14;
        Complex c1 = Complex.Zero, c2 = Complex.Zero;
        for (int i = 0; i < n; i++)
        {
            double angle = 2.0 * Math.PI * (i + 0.5) / n;
            double value = CdSpiralPlan.IsDarkAngle(angle) ? 0 : 1;
            c1 += value * Complex.FromPolarCoordinates(1, -angle);
            c2 += value * Complex.FromPolarCoordinates(1, -2 * angle);
        }
        return (c2 * Complex.Conjugate(c1 * c1)).Phase;
    }

    private static double Wrap(double angle) => Math.IEEERemainder(angle, 2.0 * Math.PI);

    private readonly record struct RateSample(double Radius, double Rate, double Weight);

    private static List<RateSample> MeasureRates(Complex[] y, Harmonics h, IEnumerable<(double, double)> regions,
        double windowMm, double everyMm)
    {
        int half = Math.Max(2, (int)Math.Round(windowMm / 2 / h.Step));
        int every = Math.Max(1, (int)Math.Round(everyMm / h.Step));
        List<RateSample> samples = [];
        foreach ((double from, double to) in regions)
            for (int c = h.Index(from) + half; c < h.Index(to) - half; c += every)
            {
                Complex sum = Complex.Zero;
                double magnitude = 0;
                for (int i = c - half; i < c + half; i++)
                {
                    Complex q = y[i + 1] * Complex.Conjugate(y[i]);
                    sum += q;
                    magnitude += q.Magnitude;
                }
                if (magnitude <= 0) continue;
                double coherence = sum.Magnitude / magnitude;
                if (coherence < 0.75) continue;
                samples.Add(new RateSample(h.Radius(c), sum.Phase / h.Step, coherence * coherence * magnitude));
            }
        double typical = samples.Count == 0 ? 0 : samples.Select(s => s.Weight).Order().ElementAt(samples.Count / 2);
        return samples.Where(s => s.Weight > 0.1 * typical)
            .Select(s => s with { Weight = Math.Min(s.Weight, 3 * typical) / typical }).ToList();
    }

    private static double Coverage(List<RateSample> samples, (double From, double To) region) =>
        samples.Count(s => s.Radius >= region.From && s.Radius <= region.To) * 0.15 / (region.To - region.From);

    private readonly record struct PhaseSample(double Radius, double Phase, double Weight);

    /// <summary>Phase of the demodulated harmonic, unwrapped outward from the strongest stretch.</summary>
    private static List<PhaseSample> UnwrapPhases(Complex[] s, Harmonics h, (double From, double To) region, double everyMm)
    {
        int every = Math.Max(1, (int)Math.Round(everyMm / h.Step));
        List<int> indices = [];
        for (int i = h.Index(region.From); i <= h.Index(region.To); i += every) indices.Add(i);
        double[] magnitude = indices.Select(i => s[i].Magnitude).ToArray();
        double typical = magnitude.Order().ElementAt(magnitude.Length / 2);
        List<PhaseSample> result = [];
        double phase = 0;
        bool started = false;
        Complex previous = Complex.Zero;
        foreach (int i in indices)
        {
            Complex value = s[i];
            if (value.Magnitude < 0.25 * typical)
            {
                started = false;
                continue;
            }
            if (!started)
            {
                // A gap: keep counting turns only when the stretch before was close.
                phase = result.Count == 0 ? value.Phase : result[^1].Phase + Wrap(value.Phase - result[^1].Phase);
                started = true;
            }
            else
            {
                phase += Wrap((value * Complex.Conjugate(previous)).Phase);
            }
            previous = value;
            result.Add(new PhaseSample(h.Radius(i), phase, Math.Min(value.Magnitude / typical, 2.0)));
        }
        return result;
    }

    // ---------------------------------------------------------------- photo geometry

    /// <summary>Maps disc millimetres (x right, y down, centre 0) to photo pixels through the rim ellipse.</summary>
    private sealed record Frame(double Cx, double Cy, double T00, double T01, double T10, double T11)
    {
        public double MillimetresPerPixel => 1.0 / Math.Sqrt(Math.Abs((T00 * T11) - (T01 * T10)));

        public (double X, double Y) ToPixel(double u, double v) => (Cx + (T00 * u) + (T01 * v), Cy + (T10 * u) + (T11 * v));

        /// <summary>Same centre; disc radius r is looked up where this frame puts radius r * factor.</summary>
        public Frame Scaled(double factor) => this with { T00 = T00 * factor, T01 = T01 * factor, T10 = T10 * factor, T11 = T11 * factor };

        public Frame Shift(double du, double dv)
        {
            (double x, double y) = ToPixel(du, dv);
            return this with { Cx = x, Cy = y };
        }

        public static Frame FromRim(IReadOnlyList<CdPhotoPoint> rim)
        {
            if (rim.Count < 3) throw new ArgumentException("Marcá al menos 3 puntos del borde del disco.");
            double mx = rim.Average(p => p.X), my = rim.Average(p => p.Y);
            double spread = rim.Max(p => Math.Max(Math.Abs(p.X - mx), Math.Abs(p.Y - my)));
            if (spread < 20) throw new ArgumentException("Los puntos del borde están muy juntos.");
            double[] xs = rim.Select(p => (p.X - mx) / spread).ToArray(), ys = rim.Select(p => (p.Y - my) / spread).ToArray();
            double a, b, c, d, e;
            if (rim.Count >= 5)
            {
                // a x^2 + b xy + c y^2 + d x + e y = 1
                double[] solution = LeastSquares(xs.Select((x, i) => new[] { x * x, x * ys[i], ys[i] * ys[i], x, ys[i] }).ToArray(),
                    xs.Select(_ => 1.0).ToArray());
                (a, b, c, d, e) = (solution[0], solution[1], solution[2], solution[3], solution[4]);
                if ((4 * a * c) - (b * b) <= 0) throw new ArgumentException("Los puntos del borde no forman un círculo; marcalos de nuevo.");
            }
            else
            {
                // x^2 + y^2 + d x + e y = f  ->  divide by f
                double[] solution = LeastSquares(xs.Select((x, i) => new[] { x, ys[i], 1.0 }).ToArray(),
                    xs.Select((x, i) => -((x * x) + (ys[i] * ys[i]))).ToArray());
                double f = -solution[2];
                if (f <= 0) throw new ArgumentException("Los puntos del borde no forman un círculo; marcalos de nuevo.");
                (a, b, c, d, e) = (1 / f, 0, 1 / f, solution[0] / f, solution[1] / f);
            }
            double det = (4 * a * c) - (b * b);
            double x0 = ((b * e) - (2 * c * d)) / det, y0 = ((b * d) - (2 * a * e)) / det;
            // Around the centre the conic reads q^T Q q = 1 + Q(centre).
            double kk = 1 + ((a * x0 * x0) + (b * x0 * y0) + (c * y0 * y0));
            double m00 = a / kk, m01 = b / 2 / kk, m11 = c / kk;
            // Symmetric inverse square root of M, scaled back to pixels and to the 60 mm rim.
            double trace = m00 + m11, diff = Math.Sqrt(((m00 - m11) * (m00 - m11) / 4) + (m01 * m01));
            double l1 = (trace / 2) + diff, l2 = (trace / 2) - diff;
            if (l2 <= 0) throw new ArgumentException("Los puntos del borde no forman un círculo; marcalos de nuevo.");
            double angle = 0.5 * Math.Atan2(2 * m01, m00 - m11);
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            double s1 = spread / Math.Sqrt(l1) / DiscRadiusMm, s2 = spread / Math.Sqrt(l2) / DiscRadiusMm;
            // R diag(s1, s2) R^T
            double t00 = (cos * cos * s1) + (sin * sin * s2), t11 = (sin * sin * s1) + (cos * cos * s2);
            double t01 = cos * sin * (s1 - s2);
            return new Frame(mx + (x0 * spread), my + (y0 * spread), t00, t01, t01, t11);
        }
    }

    /// <summary>Half the width of the strip left out around each guide circle: the line plus the photo's blur.</summary>
    private const double GuideMaskMm = (CdSpiralPlan.GuideWidthMm / 2) + 0.12;

    /// <summary>
    /// Where the photo shows each guide circle, in millimetres of the rim frame. On a fine disc they sit where
    /// the guessed track puts them, within micrometres; on a search disc within about half a millimetre.
    /// </summary>
    private static List<(double Guide, double Seen)> FindGuides(CdSpiralPlan plan, CdPhotoImage photo, Frame frame,
        CentreCurve centres, double step)
    {
        double reach = plan.IsSearch ? 0.85 : 0.3;
        List<(double, double)> found = [];
        foreach (double guide in plan.GuideRadii)
        {
            (double du, double dv) = centres.At(guide);
            if (DarkLineRadius(photo, frame.Shift(du, dv), guide - reach, guide + reach, step) is { } seen)
                found.Add((guide, seen));
        }
        return found;
    }

    /// <summary>
    /// The photo's radial scale on a fine disc, from the outer guide circles (the median, so one misread circle
    /// does not count). The rim alone gives it only to the tolerance of the disc diameter.
    /// </summary>
    private static double? GuideScale(List<(double Guide, double Seen)> guides)
    {
        List<double> ratios = guides.Where(g => g.Guide > 35).Select(g => g.Seen / g.Guide).ToList();
        if (ratios.Count < 3) return null;
        double median = ratios.Order().ElementAt(ratios.Count / 2);
        return Math.Abs(median - 1) < 0.02 ? median : null;
    }

    /// <summary>Radius of the darkest circle between two radii, to a fraction of a pixel.</summary>
    private static double? DarkLineRadius(CdPhotoImage photo, Frame frame, double from, double to, double step)
    {
        double[] profile = CentreCurve.Profile(photo, frame, from, to, step, 1440);
        int best = -1;
        for (int i = 1; i + 1 < profile.Length; i++)
            if (!double.IsNaN(profile[i]) && (best < 0 || profile[i] < profile[best])) best = i;
        if (best < 2 || best + 2 >= profile.Length) return null;
        double left = profile[best - 1], right = profile[best + 1], denominator = left - (2 * profile[best]) + right;
        double offset = denominator > 0 ? 0.5 * (left - right) / denominator : 0;
        return from + ((best + offset) * step);
    }

    private static double[] LeastSquares(double[][] rows, double[] targets)
    {
        int n = rows[0].Length;
        double[,] m = new double[n, n + 1];
        for (int r = 0; r < rows.Length; r++)
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) m[i, j] += rows[r][i] * rows[r][j];
                m[i, n] += rows[r][i] * targets[r];
            }
        return Solve(m, n);
    }

    internal static double[] Solve(double[,] m, int n)
    {
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < n; r++) if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-300) throw new ArgumentException("Los puntos del borde no alcanzan para ubicar el disco.");
            for (int j = 0; j <= n; j++) (m[col, j], m[pivot, j]) = (m[pivot, j], m[col, j]);
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double factor = m[r, col] / m[col, col];
                for (int j = col; j <= n; j++) m[r, j] -= factor * m[col, j];
            }
        }
        double[] x = new double[n];
        for (int i = 0; i < n; i++) x[i] = m[i, n] / m[i, i];
        return x;
    }

    /// <summary>
    /// Where the disc centre is, in the photo, for each radius. A few pixels of error blur the fast swirls, and a
    /// tilted camera moves the centre of every ring by a different amount: proportional to the square of the
    /// radius, along the tilt. Circular edges (the hole, where the drawing starts and ends, the dark ring between
    /// the zones, the inverted rings of a fine disc) are sharpest, averaged around the circle, only from their
    /// true centre; that does not depend on the calibration, so a wrong centre cannot fake it. A curve
    /// centre0 + k * r^2 is fitted through the centres of those edges.
    /// </summary>
    private sealed class CentreCurve
    {
        private readonly double _u0, _v0, _ku, _kv;

        private CentreCurve(double u0, double v0, double ku, double kv)
        {
            _u0 = u0;
            _v0 = v0;
            _ku = ku;
            _kv = kv;
        }

        public (double Du, double Dv) At(double radius) => (_u0 + (_ku * radius * radius), _v0 + (_kv * radius * radius));

        public static CentreCurve Measure(CdSpiralPlan plan, CdPhotoImage photo, Frame frame, double start, double end, double step)
        {
            _ = start;
            _ = step;
            // The hole; on a search disc the start and end of the drawing and the dark ring between the zones; on a
            // fine disc each guide circle, which sits where the guessed track puts it within micrometres (the
            // window stays clear of the half-moon's flips, half a millimetre away).
            List<(double From, double To)> anchors = [(5.8, 9.4)];
            if (plan.IsSearch)
            {
                anchors.Add((CdSpiralPlan.InnerZoneStartMm - 1.2, CdSpiralPlan.InnerZoneStartMm + 1.2));
                anchors.Add((CdSpiralPlan.InnerZoneEndMm - 1.0, CdSpiralPlan.OuterZoneStartMm + 1.0));
                anchors.Add((plan.OuterEndMm - 1.2, Math.Min(end, plan.OuterEndMm + 1.2)));
                foreach (double guide in plan.GuideRadii) anchors.Add((guide - 0.85, guide + 0.85));
            }
            else
            {
                foreach (double guide in plan.GuideRadii) anchors.Add((guide - 0.3, guide + 0.3));
            }

            double pixel = frame.MillimetresPerPixel;
            List<(double Radius, double Du, double Dv, double Weight)> found = [];
            object gate = new();
            Parallel.ForEach(anchors, anchor =>
            {
                (double du, double dv, double weight) = Search(photo, frame, anchor.From, anchor.To, 0.5 * pixel);
                lock (gate) found.Add(((anchor.From + anchor.To) / 2, du, dv, weight));
            });
            List<(double Radius, double Du, double Dv, double Weight)> used = found.Where(x => x.Weight > 0.05).ToList();
            if (used.Count == 0) return new CentreCurve(0, 0, 0, 0);
            if (Trace is { } trace)
                foreach ((double r, double du, double dv, double w) in found.OrderBy(x => x.Radius))
                    trace(FormattableString.Invariant($"centre r={r:F1} du={du:F3} dv={dv:F3} w={w:F2}"));
            // Weights only say an edge was found; past a point they would let one strong misread pull the curve.
            double cap = used.Select(x => x.Weight).Order().ElementAt(used.Count / 2) * 2;
            used = used.Select(x => x with { Weight = Math.Min(x.Weight, cap) }).ToList();
            // Drop the worst point, one at a time, until the curve passes within 0.1 mm of every one left.
            while (true)
            {
                (double u0, double ku) = FitQuadratic(used.Select(x => (x.Radius, x.Du, x.Weight)).ToList());
                (double v0, double kv) = FitQuadratic(used.Select(x => (x.Radius, x.Dv, x.Weight)).ToList());
                CentreCurve curve = new(u0, v0, ku, kv);
                (double Radius, double Du, double Dv, double Weight) worst = used.MaxBy(x => Miss(curve, x.Radius, x.Du, x.Dv));
                if (used.Count <= 3 || Miss(curve, worst.Radius, worst.Du, worst.Dv) < 0.1)
                {
                    Trace?.Invoke(FormattableString.Invariant($"centre curve: {used.Count} of {found.Count} points, u {u0:F3}{ku:+0.00000;-0.00000}r2, v {v0:F3}{kv:+0.00000;-0.00000}r2"));
                    return curve;
                }
                used.Remove(worst);
            }
        }

        private static double Miss(CentreCurve curve, double radius, double du, double dv)
        {
            (double pu, double pv) = curve.At(radius);
            return Math.Max(Math.Abs(pu - du), Math.Abs(pv - dv));
        }

        private static (double A, double K) FitQuadratic(List<(double Radius, double Value, double Weight)> points)
        {
            if (points.Count < 2 || points.Max(p => p.Radius) - points.Min(p => p.Radius) < 10)
            {
                double mean = points.Sum(p => p.Weight * p.Value) / points.Sum(p => p.Weight);
                return (mean, 0);
            }
            double s0 = 0, s1 = 0, s2 = 0, t0 = 0, t1 = 0;
            foreach ((double radius, double value, double weight) in points)
            {
                double q = radius * radius;
                s0 += weight;
                s1 += weight * q;
                s2 += weight * q * q;
                t0 += weight * value;
                t1 += weight * value * q;
            }
            double det = (s0 * s2) - (s1 * s1);
            return (((t0 * s2) - (t1 * s1)) / det, ((s0 * t1) - (s1 * t0)) / det);
        }

        /// <summary>Centre offset that makes the edges between two radii sharpest, and how much sharper than typical.</summary>
        private static (double Du, double Dv, double Weight) Search(CdPhotoImage photo, Frame frame, double from, double to,
            double step)
        {
            double Score(double du, double dv)
            {
                double[] profile = Profile(photo, frame.Shift(du, dv), from, to, step, 720);
                double total = 0;
                for (int i = 1; i + 1 < profile.Length; i++)
                {
                    double g = profile[i + 1] - profile[i - 1];
                    if (!double.IsNaN(g)) total += g * g;
                }
                return total;
            }

            double bestU = 0, bestV = 0, best = Score(0, 0);
            List<double> all = [];
            foreach ((double range, double grid) in new[] { (3.0, 0.25), (0.25, 0.05), (0.05, 0.0125) })
            {
                double cu = bestU, cv = bestV;
                int steps = (int)Math.Round(range / grid);
                for (int i = -steps; i <= steps; i++)
                    for (int j = -steps; j <= steps; j++)
                    {
                        double score = Score(cu + (i * grid), cv + (j * grid));
                        if (grid >= 0.25) all.Add(score);
                        if (score > best)
                        {
                            best = score;
                            bestU = cu + (i * grid);
                            bestV = cv + (j * grid);
                        }
                    }
            }
            double median = all.Order().ElementAt(all.Count / 2);
            return (bestU, bestV, median > 0 ? (best / median) - 1 : 0);
        }

        /// <summary>Mean brightness around each circle.</summary>
        internal static double[] Profile(CdPhotoImage photo, Frame frame, double from, double to, double step, int angles)
        {
            int count = (int)Math.Floor((to - from) / step) + 1;
            double[] result = new double[count];
            for (int i = 0; i < count; i++)
            {
                double radius = from + (i * step), sum = 0;
                int used = 0;
                for (int k = 0; k < angles; k++)
                {
                    double a = 2.0 * Math.PI * k / angles;
                    (double x, double y) = frame.ToPixel(radius * Math.Cos(a), radius * Math.Sin(a));
                    double value = photo.Sample(x, y);
                    if (double.IsNaN(value)) continue;
                    sum += value;
                    used++;
                }
                result[i] = used > angles * 0.8 ? sum / used : double.NaN;
            }
            return result;
        }
    }

    /// <summary>First and second angular harmonics of the brightness at every radius.</summary>
    private sealed class Harmonics
    {
        private Harmonics(double start, double step, Complex[] z1, Complex[] z2)
        {
            Start = start;
            Step = step;
            Z1 = z1;
            Z2 = z2;
        }

        public double Start { get; }

        public double Step { get; }

        public Complex[] Z1 { get; }

        public Complex[] Z2 { get; }

        public int Count => Z1.Length;

        private bool[]? _masked;

        /// <summary>Leaves out the radii between two values (sets their harmonics to zero, now and in <see cref="Masked"/>).</summary>
        public void Mask(double from, double to)
        {
            _masked ??= new bool[Count];
            for (int i = Index(from); i <= Index(to); i++)
            {
                _masked[i] = true;
                Z1[i] = Z2[i] = Complex.Zero;
            }
        }

        public Complex[] Masked(Complex[] values)
        {
            if (_masked is not null)
                for (int i = 0; i < values.Length; i++)
                    if (_masked[i]) values[i] = Complex.Zero;
            return values;
        }

        public double Radius(int index) => Start + (index * Step);

        public int Index(double radius) => Math.Clamp((int)Math.Round((radius - Start) / Step), 0, Count - 1);

        public static Harmonics Empty(double start, double end, double step)
        {
            int count = (int)Math.Ceiling((end - start) / step) + 1;
            return new Harmonics(start, step, new Complex[count], new Complex[count]);
        }

        /// <summary>Measures the radii from <paramref name="from"/> (inclusive) to <paramref name="to"/> (exclusive).</summary>
        public void Fill(CdPhotoImage photo, Frame frame, double from, double to, int angles)
        {
            int first = Math.Max(0, (int)Math.Ceiling((from - Start) / Step));
            int last = Math.Min(Count, (int)Math.Ceiling((to - Start) / Step));
            Harmonics part = Measure(photo, frame, Start + (first * Step), Start + ((last - 1) * Step), Step, angles);
            Array.Copy(part.Z1, 0, Z1, first, Math.Min(part.Count, last - first));
            Array.Copy(part.Z2, 0, Z2, first, Math.Min(part.Count, last - first));
        }

        public static Harmonics Measure(CdPhotoImage photo, Frame frame, double start, double end, double step, int angles)
        {
            int count = (int)Math.Floor(((end - start) / step) + 1e-9) + 1;
            Complex[] z1 = new Complex[count], z2 = new Complex[count];
            double[] cos = new double[angles], sin = new double[angles];
            for (int k = 0; k < angles; k++)
            {
                cos[k] = Math.Cos(2.0 * Math.PI * k / angles);
                sin[k] = Math.Sin(2.0 * Math.PI * k / angles);
            }
            Parallel.For(0, count, i =>
            {
                double radius = start + (i * step);
                double re1 = 0, im1 = 0, re2 = 0, im2 = 0, sum = 0;
                int used = 0;
                for (int k = 0; k < angles; k++)
                {
                    (double x, double y) = frame.ToPixel(radius * cos[k], radius * sin[k]);
                    double value = photo.Sample(x, y);
                    if (double.IsNaN(value)) continue;
                    used++;
                    sum += value;
                    // e^{-i a} and e^{-2 i a}
                    re1 += value * cos[k];
                    im1 -= value * sin[k];
                    int k2 = (2 * k) % angles;
                    re2 += value * cos[k2];
                    im2 -= value * sin[k2];
                }
                if (used < angles * 0.8) return;
                double mean = sum / used;
                // Subtract the mean so missing samples do not leak the average brightness into the harmonics.
                double re1c = 0, im1c = 0, re2c = 0, im2c = 0;
                if (used < angles)
                {
                    for (int k = 0; k < angles; k++)
                    {
                        (double x, double y) = frame.ToPixel(radius * cos[k], radius * sin[k]);
                        if (!double.IsNaN(photo.Sample(x, y))) continue;
                        int k2 = (2 * k) % angles;
                        re1c += mean * cos[k];
                        im1c -= mean * sin[k];
                        re2c += mean * cos[k2];
                        im2c -= mean * sin[k2];
                    }
                }
                z1[i] = new Complex(re1 + re1c, im1 + im1c) / angles;
                z2[i] = new Complex(re2 + re2c, im2 + im2c) / angles;
            });
            return new Harmonics(start, step, z1, z2);
        }
    }

    // ---------------------------------------------------------------- models

    /// <summary>
    /// How fast the half-moon winds, in radians per millimetre, at actual radius r on a disc whose track is
    /// (t0, t1): 2L/A * (r / drawnRadius(p) - 1), with p the fraction of the track at r. The photo's millimetres
    /// are only as good as the disc diameter (±0.25 %), and on a search disc the rate changes fast with radius
    /// on purpose, so the scale of the photo is fitted too: true radius = scale * photo radius.
    /// </summary>
    private sealed class RateModel(CdSpiralPlan plan)
    {
        private readonly double _length = CdSpiralPlan.TrackLengthMm(plan.Record.Sectors);

        public double Predict(double radius, double t0, double t1, double scale = 1.0)
        {
            double r = radius * scale;
            double range = (t1 * t1) - (t0 * t0);
            double progress = ((r * r) - (t0 * t0)) / range;
            double drawn = plan.DrawnRadius(progress);
            return double.IsNaN(drawn) ? double.NaN : scale * 2.0 * _length / range * ((r / drawn) - 1.0);
        }

        /// <summary>
        /// A photo resolves a fast swirl poorly: its measured rate falls short. Both sides are compared through
        /// this soft limit, so the fit rests on where the swirl is slow, which is what the disc is built for.
        /// </summary>
        private const double Saturation = 8.0;

        private static double Squash(double rate) => Saturation * Math.Tanh(rate / Saturation);

        private double Fitted(double radius, double t0, double t1, double scale) => Squash(Predict(radius, t0, t1, scale));

        private double Cost(List<RateSample> samples, double t0, double t1, double scale, double clip)
        {
            double cost = 0;
            foreach (RateSample s in samples)
            {
                double predicted = Fitted(s.Radius, t0, t1, scale);
                double residual = double.IsNaN(predicted) ? clip : Squash(s.Rate) - predicted;
                cost += s.Weight * Math.Min(residual * residual, clip * clip);
            }
            return cost;
        }

        public (double R0, double R1, double Cost) GridSearch(List<RateSample> samples, double min0, double max0,
            double min1, double max1, double grid)
        {
            int n0 = (int)Math.Round((max0 - min0) / grid), n1 = (int)Math.Round((max1 - min1) / grid);
            double[] best = new double[n0 + 1];
            int[] bestJ = new int[n0 + 1];
            Parallel.For(0, n0 + 1, i =>
            {
                best[i] = double.MaxValue;
                for (int j = 0; j <= n1; j++)
                {
                    double cost = Cost(samples, min0 + (i * grid), min1 + (j * grid), 1.0, 4.0);
                    if (cost < best[i])
                    {
                        best[i] = cost;
                        bestJ[i] = j;
                    }
                }
            });
            int bi = Array.IndexOf(best, best.Min());
            return (min0 + (bi * grid), min1 + (bestJ[bi] * grid), best[bi]);
        }

        /// <summary>Gauss-Newton on (t0, t1, scale), with the scale held near 1 by the rim's ±0.5 %.</summary>
        public (double R0, double R1, double Rms, double[,] Covariance) Refine(List<RateSample> samples, double t0, double t1)
        {
            const double scalePrior = 0.005;
            double scale = 1.0, clip = 3.0, rms = double.NaN;
            double[,] normal = new double[3, 3];
            for (int iteration = 0; iteration < 20; iteration++)
            {
                const double h = 1e-6;
                double[,] m = new double[3, 4];
                double sumW = 0, sumR = 0;
                foreach (RateSample s in samples)
                {
                    double predicted = Fitted(s.Radius, t0, t1, scale);
                    if (double.IsNaN(predicted)) continue;
                    double residual = Squash(s.Rate) - predicted;
                    if (Math.Abs(residual) > clip) continue;
                    double[] g =
                    [
                        (Fitted(s.Radius, t0 + h, t1, scale) - Fitted(s.Radius, t0 - h, t1, scale)) / (2 * h),
                        (Fitted(s.Radius, t0, t1 + h, scale) - Fitted(s.Radius, t0, t1 - h, scale)) / (2 * h),
                        (Fitted(s.Radius, t0, t1, scale + h) - Fitted(s.Radius, t0, t1, scale - h)) / (2 * h),
                    ];
                    if (g.Any(double.IsNaN)) continue;
                    for (int a = 0; a < 3; a++)
                    {
                        for (int b = 0; b < 3; b++) m[a, b] += s.Weight * g[a] * g[b];
                        m[a, 3] += s.Weight * g[a] * residual;
                    }
                    sumW += s.Weight;
                    sumR += s.Weight * residual * residual;
                }
                if (sumW <= 0) break;
                rms = Math.Sqrt(sumR / sumW);
                double prior = sumW * Math.Max(rms * rms, 0.25) / (scalePrior * scalePrior);
                m[2, 2] += prior;
                m[2, 3] += prior * (1.0 - scale);
                for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) normal[a, b] = m[a, b];
                double[] step = Solve(m, 3);
                t0 += Math.Clamp(step[0], -0.05, 0.05);
                t1 += Math.Clamp(step[1], -0.05, 0.05);
                scale += Math.Clamp(step[2], -0.005, 0.005);
                if (iteration >= 4) clip = Math.Max(1.0, Math.Min(clip, 4 * rms));
                if (Math.Abs(step[0]) < 1e-9 && Math.Abs(step[1]) < 1e-9 && iteration > 5) break;
            }
            Trace?.Invoke(FormattableString.Invariant($"rate fit: scale {scale:F5}, rms {rms:F3}"));
            double[,] cov3 = Covariance(normal, rms * rms, samples.Count, 0.15 / 0.4);
            return (t0, t1, rms, new double[,] { { cov3[0, 0], cov3[0, 1] }, { cov3[1, 0], cov3[1, 1] } });
        }
    }

    private sealed record PhaseFit(double R0, double R1, double Rms, double[,] Covariance);

    /// <summary>Where the half-moon points: drawnAngle(p) - trackAngle(r) + constant.</summary>
    private sealed class PhaseModel(CdSpiralPlan plan)
    {
        private readonly double _length = CdSpiralPlan.TrackLengthMm(plan.Record.Sectors);

        private double Predict(double radius, double t0, double t1)
        {
            double range = (t1 * t1) - (t0 * t0);
            double progress = ((radius * radius) - (t0 * t0)) / range;
            double drawn = plan.DrawnAngle(progress, out _);
            return drawn - (2.0 * _length * (radius - t0) / range);
        }

        public PhaseFit? Fit(List<PhaseSample> samples, double t0, double t1)
        {
            if (samples.Count < 20) return null;
            double offset = MeanOffset(samples, t0, t1);
            double clip = double.MaxValue, rms = double.NaN;
            double[,] normal = new double[3, 3];
            int used = 0;
            for (int iteration = 0; iteration < 25; iteration++)
            {
                const double h = 1e-7;
                double[,] m = new double[3, 4];
                double sumW = 0, sumR = 0;
                used = 0;
                foreach (PhaseSample s in samples)
                {
                    double predicted = Predict(s.Radius, t0, t1) + offset;
                    double residual = s.Phase - predicted;
                    if (double.IsNaN(residual) || Math.Abs(residual) > clip) continue;
                    double g0 = (Predict(s.Radius, t0 + h, t1) - Predict(s.Radius, t0 - h, t1)) / (2 * h);
                    double g1 = (Predict(s.Radius, t0, t1 + h) - Predict(s.Radius, t0, t1 - h)) / (2 * h);
                    double[] g = [g0, g1, 1.0];
                    for (int a = 0; a < 3; a++)
                    {
                        for (int b = 0; b < 3; b++) m[a, b] += s.Weight * g[a] * g[b];
                        m[a, 3] += s.Weight * g[a] * residual;
                    }
                    sumW += s.Weight;
                    sumR += s.Weight * residual * residual;
                    used++;
                }
                if (used < 20) return null;
                for (int a = 0; a < 3; a++) for (int b = 0; b < 3; b++) normal[a, b] = m[a, b];
                rms = Math.Sqrt(sumR / sumW);
                double[] step = Solve(m, 3);
                t0 += Math.Clamp(step[0], -0.01, 0.01);
                t1 += Math.Clamp(step[1], -0.01, 0.01);
                offset += step[2];
                if (iteration >= 3) clip = Math.Max(0.25, Math.Min(clip, 4 * rms));
                if (Math.Abs(step[0]) < 1e-10 && Math.Abs(step[1]) < 1e-10 && iteration > 5) break;
            }
            if (used < samples.Count / 2) return null;
            double[,] cov3 = Covariance(normal, rms * rms, used, 0.05 / (2 * CdSpiralPlan.FlipWidthMm));
            return new PhaseFit(t0, t1, rms, new double[,] { { cov3[0, 0], cov3[0, 1] }, { cov3[1, 0], cov3[1, 1] } });
        }

        private double MeanOffset(List<PhaseSample> samples, double t0, double t1)
        {
            // The unwrapped phase is continuous, so the offset is a plain weighted mean.
            double sum = 0, weight = 0;
            foreach (PhaseSample s in samples)
            {
                sum += s.Weight * (s.Phase - Predict(s.Radius, t0, t1));
                weight += s.Weight;
            }
            return sum / weight;
        }
    }

    /// <summary>Inverse normal matrix times the residual variance, widened for correlated neighbouring samples.</summary>
    private static double[,] Covariance(double[,] normal, double variance, int count, double independentFraction)
    {
        int n = normal.GetLength(0);
        double[,] m = new double[n, 2 * n];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) m[i, j] = normal[i, j];
            m[i, n + i] = 1;
        }
        for (int col = 0; col < n; col++)
        {
            double pivot = m[col, col];
            if (Math.Abs(pivot) < 1e-300) return new double[n, n];
            for (int j = 0; j < 2 * n; j++) m[col, j] /= pivot;
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double f = m[r, col];
                for (int j = 0; j < 2 * n; j++) m[r, j] -= f * m[col, j];
            }
        }
        double widen = 1.0 / Math.Clamp(independentFraction, 1e-3, 1.0);
        double[,] result = new double[n, n];
        for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) result[i, j] = m[i, n + j] * variance * widen;
        _ = count;
        return result;
    }
}
