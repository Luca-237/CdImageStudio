using System.Globalization;

namespace DiscImageStudio.Cd;

/// <summary>A calibration disc pattern that can be written as a CD-DA track.</summary>
public interface ICdCalibrationDisc
{
    CdRulerRecord Record { get; }

    CdDiscParameters Nominal { get; }

    byte SampleGray(long position);

    string Describe();
}

public static class CdCalibrationDiscs
{
    /// <summary>Last round: after the line disc the geometry is final.</summary>
    public const int LastRound = CdLinePlan.LineRound;

    /// <summary>Ruler discs for rounds 1 to 3, the straight-line disc for round 4.</summary>
    public static ICdCalibrationDisc Create(CdRulerRecord record) =>
        record.Round == CdLinePlan.LineRound ? new CdLinePlan(record) : new CdRulerPlan(record);
}

/// <summary>A radial line band: lines start at its inner radius and end at its outer radius.</summary>
public sealed record CdLineSet(string Id, double InnerRadiusMm, double OuterRadiusMm, double AngleOffsetRadians);

/// <summary>
/// Round 4, straight lines. The ruler rounds match the local track radius at two places, which leaves the
/// picture sharp but slightly twisted (straight lines bend, a few degrees from centre to edge). Here every
/// line of a band is drawn with a slightly different geometry: only the right one comes out as a straight
/// line pointing at the centre of the hole; the others lean one way or the other. The inner band measures the
/// twist between 26 and 40.5 mm, the outer band between 42 and 57 mm (or up to half a millimetre before the end
/// of the written area, on discs whose track ends before 57.5 mm); each band varies the geometry in a direction
/// that leaves the other band's twist unchanged, so the two answers are independent.
/// See docs/CALIBRACION_REGLA.md.
/// </summary>
public sealed class CdLinePlan : ICdCalibrationDisc
{
    public const int LineRound = 4;
    public const int LinesPerSet = 61;

    /// <summary>Twist (over its band) between neighbouring lines.</summary>
    public const double TwistStepRadians = 1.5 * Math.PI / 180.0;

    public const double LineWidthMm = 0.6;
    private const double CountingLineWidthMm = 1.2;
    private const double FirstLineBlockWidthMm = 2.0;
    private const double SecondLineBlockWidthMm = 1.5;
    private const double BlockLengthMm = 2.0;
    private const double SeparatorInnerMm = 41.1, SeparatorOuterMm = 41.4;

    private const byte Dark = 0;
    private const byte Light = 255;

    public static readonly CdLineSet InnerSet = new("A", 26.0, 40.5, 0);

    /// <summary>
    /// The outer band at its full size. Half a spacing apart from the inner band, so a line of one band never
    /// continues a line of the other. <see cref="OuterBand"/> is the band actually drawn on a given disc.
    /// </summary>
    public static readonly CdLineSet OuterSet = new("B", 42.0, 57.0, Math.PI / LinesPerSet);

    /// <summary>Blank kept between the outer band and the end of the written area.</summary>
    public const double OuterBandMarginMm = 0.5;

    /// <summary>Shortest outer band that still measures its twist (a ruler round needs the disc to reach 56 mm).</summary>
    public const double MinimumOuterBandMm = 10.0;

    private readonly SetGeometry _inner, _outer;
    private readonly long _separatorStart, _separatorEnd;

    public CdLinePlan(CdRulerRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Round != LineRound)
            throw new ArgumentException($"The straight-line disc is round {LineRound}.", nameof(record));
        Record = record;
        Nominal = new CdDiscParameters(record.InnerRadiusMm, record.OuterRadiusMm, record.Sectors,
            ImageOuterRadiusMm: record.OuterRadiusMm, UsableSectors: record.UsableSectors);
        Nominal.Validate();
        // Discs whose track ends before 57.5 mm (shorter pitch or slower scanning) still get the whole band, cut
        // short before the end of the written area; on every other disc the band is the full 42-57 mm.
        double outerEnd = Math.Min(OuterSet.OuterRadiusMm, Nominal.OutputOuterRadiusMm - OuterBandMarginMm);
        if (!(outerEnd - OuterSet.InnerRadiusMm >= MinimumOuterBandMm))
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"The written area of the disc ends at {Nominal.OutputOuterRadiusMm:F3} mm, too close to the centre "
                + $"for the outer band ({OuterSet.InnerRadiusMm} mm + {MinimumOuterBandMm} mm)."), nameof(record));
        InnerBand = InnerSet;
        OuterBand = OuterSet with { OuterRadiusMm = outerEnd };

        // Twist of a band = θ(end) − θ(start). Its gradient with respect to (r0, R) gives the 2×2 system whose
        // inverse columns change one band's twist by exactly one radian and the other band's not at all.
        (double u0, double uR) = TwistGradient(InnerBand);
        (double v0, double vR) = TwistGradient(OuterBand);
        double det = u0 * vR - uR * v0;
        if (Math.Abs(det) < 1e-9) throw new InvalidOperationException("Degenerate line calibration geometry.");
        InnerDirection = (vR / det, -v0 / det);
        OuterDirection = (-uR / det, u0 / det);
        _inner = new SetGeometry(this, InnerBand, InnerDirection);
        _outer = new SetGeometry(this, OuterBand, OuterDirection);
        _separatorStart = ByteAt(SeparatorInnerMm);
        _separatorEnd = ByteAt(SeparatorOuterMm);
    }

    public CdRulerRecord Record { get; }

    public CdDiscParameters Nominal { get; }

    /// <summary>The inner band drawn on this disc (always <see cref="InnerSet"/>).</summary>
    public CdLineSet InnerBand { get; }

    /// <summary>The outer band drawn on this disc: <see cref="OuterSet"/>, cut short on discs that end early.</summary>
    public CdLineSet OuterBand { get; }

    /// <summary>Change of (r0, R) in mm that adds one radian of twist to the inner band only.</summary>
    public (double InnerMm, double OuterMm) InnerDirection { get; }

    /// <summary>Change of (r0, R) in mm that adds one radian of twist to the outer band only.</summary>
    public (double InnerMm, double OuterMm) OuterDirection { get; }

    /// <summary>Line 31 of 61 repeats the current geometry; the others add ±1.5° of twist per line.</summary>
    public static double CentreLine => (LinesPerSet + 1) / 2.0;

    public static double TwistOf(double line) => (line - CentreLine) * TwistStepRadians;

    public byte SampleGray(long position)
    {
        if (position >= _separatorStart && position < _separatorEnd) return Dark;
        SetGeometry? set = _inner.Contains(position) ? _inner : _outer.Contains(position) ? _outer : null;
        return set is not null && set.IsLine(position) ? Dark : Light;
    }

    /// <summary>Geometry the given line (1..61, fractions allowed) of a band was drawn with.</summary>
    public CdDiscParameters HypothesisFor(string setId, double line)
    {
        (double di, double dr) = setId == InnerSet.Id ? InnerDirection : setId == OuterSet.Id ? OuterDirection
            : throw new ArgumentOutOfRangeException(nameof(setId));
        double t = TwistOf(line);
        return Nominal with { InnerRadiusMm = Nominal.InnerRadiusMm + t * di, OuterRadiusMm = Nominal.OuterRadiusMm + t * dr };
    }

    /// <summary>
    /// The lines that point straight at the centre of the hole, 1 = the line with blocks at both ends,
    /// counted towards the line with a block only at its outer end. Halves (e.g. 30.5) are allowed.
    /// The geometry is final after this round.
    /// </summary>
    public CdRulerRecord Solve(double innerLine, double outerLine)
    {
        Validate(innerLine);
        Validate(outerLine);
        double ti = TwistOf(innerLine), to = TwistOf(outerLine);
        double r0 = Nominal.InnerRadiusMm + ti * InnerDirection.InnerMm + to * OuterDirection.InnerMm;
        double r1 = Nominal.OuterRadiusMm + ti * InnerDirection.OuterMm + to * OuterDirection.OuterMm;
        if (!(r0 > 0) || !(r1 > r0))
            throw new InvalidOperationException("The chosen lines do not describe a valid disc; check the line numbers.");
        return Record with { InnerRadiusMm = r0, OuterRadiusMm = r1 };
    }

    /// <summary>One of the two outermost lines: the twist may lie outside this disc's range.</summary>
    public static bool IsNearEdge(double line) => line < 2.5 || line > LinesPerSet - 1.5;

    private static void Validate(double line)
    {
        if (!(line >= 1 && line <= LinesPerSet))
            throw new ArgumentOutOfRangeException(nameof(line), $"Lines are numbered 1..{LinesPerSet}.");
    }

    public string Describe()
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Round {LineRound} (straight lines): r0={Nominal.InnerRadiusMm:F6} r1={Nominal.OuterRadiusMm:F6} sectors={Nominal.Sectors}");
        foreach ((CdLineSet set, (double i, double o) d) in new[] { (InnerBand, InnerDirection), (OuterBand, OuterDirection) })
            text.AppendLine(CultureInfo.InvariantCulture,
                $"Band {set.Id}: {set.InnerRadiusMm}-{set.OuterRadiusMm:0.###} mm, {LinesPerSet} lines, "
                + $"twist step {TwistStepRadians * 180 / Math.PI:F2} deg = ({d.i * TwistStepRadians * 1000:F5}, {d.o * TwistStepRadians * 1000:F5}) um");
        return text.ToString();
    }

    private (double D0, double DR) TwistGradient(CdLineSet set)
    {
        double ps = Progress(ByteAt(set.InnerRadiusMm)), pe = Progress(ByteAt(set.OuterRadiusMm));
        (double s0, double sR) = ThetaGradient(ps);
        (double e0, double eR) = ThetaGradient(pe);
        return (e0 - s0, eR - sR);
    }

    /// <summary>∂θ/∂r0 and ∂θ/∂R at progress p for θ = 2L(r − r0)/(R² − r0²), r² = r0² + p(R² − r0²).</summary>
    internal (double D0, double DR) ThetaGradient(double progress)
    {
        double a0 = Nominal.InnerRadiusMm, aR = Nominal.OuterRadiusMm;
        double s = aR * aR - a0 * a0, r = Math.Sqrt(a0 * a0 + progress * s);
        double length = 2 * Nominal.TotalTimeSeconds * Nominal.LinearVelocityMmPerSecond;
        double d0 = length * ((a0 * (1 - progress) / r - 1) / s + 2 * a0 * (r - a0) / (s * s));
        double dR = length * ((progress * aR / r) / s - 2 * aR * (r - a0) / (s * s));
        return (d0, dR);
    }

    private double Progress(long position) => (double)position / Nominal.GeometryBytes;

    private long ByteAt(double radiusMm)
    {
        double r0 = Nominal.InnerRadiusMm, r1 = Nominal.OuterRadiusMm;
        double progress = (radiusMm * radiusMm - r0 * r0) / (r1 * r1 - r0 * r0);
        return (long)Math.Round(Math.Clamp(progress, 0, 1) * Nominal.GeometryBytes);
    }

    private static double WrapToPi(double angle)
    {
        double wrapped = angle % (2 * Math.PI);
        if (wrapped > Math.PI) wrapped -= 2 * Math.PI;
        else if (wrapped < -Math.PI) wrapped += 2 * Math.PI;
        return wrapped;
    }

    private sealed class SetGeometry
    {
        private const double Spacing = 2 * Math.PI / LinesPerSet;
        private readonly CdLinePlan _plan;
        private readonly CdLineSet _set;
        private readonly (double I, double O) _direction;
        private readonly long _start, _end;
        private readonly double _startDerivative;

        public SetGeometry(CdLinePlan plan, CdLineSet set, (double, double) direction)
        {
            _plan = plan;
            _set = set;
            _direction = direction;
            _start = plan.ByteAt(set.InnerRadiusMm);
            _end = plan.ByteAt(set.OuterRadiusMm);
            _startDerivative = Derivative(plan.Progress(_start));
        }

        public bool Contains(long position) => position >= _start && position < _end;

        /// <summary>
        /// Line k is drawn where θ(p) + t_k·ΔD(p) = φ_k, with t_k its twist and ΔD the growth of ∂θ/∂t since the
        /// band start (0 at the inner end, 1 at the outer end), so all lines start at their nominal angle.
        /// </summary>
        public bool IsLine(long position)
        {
            double radius = _plan.Nominal.RadiusFromByte(position);
            double theta = _plan.Nominal.ThetaFromRadius(radius);
            double growth = Derivative(_plan.Progress(position)) - _startDerivative;
            double step = Spacing - TwistStepRadians * growth;
            double centre = CentreLine - 1;
            double target = theta - _set.AngleOffsetRadians - centre * TwistStepRadians * growth;
            double wrapped = target % (2 * Math.PI);
            if (wrapped < 0) wrapped += 2 * Math.PI;
            double guess = wrapped / step;
            Span<int> candidates = [(int)Math.Floor(guess), (int)Math.Ceiling(guess), 0, LinesPerSet - 1];
            foreach (int raw in candidates)
            {
                int k = Math.Clamp(raw, 0, LinesPerSet - 1);
                double residual = WrapToPi(theta + (k - centre) * TwistStepRadians * growth
                    - _set.AngleOffsetRadians - k * Spacing);
                if (Math.Abs(residual) * radius <= WidthMm(k, radius) / 2) return true;
            }
            return false;
        }

        private double Derivative(double progress)
        {
            (double d0, double dR) = _plan.ThetaGradient(progress);
            return d0 * _direction.I + dR * _direction.O;
        }

        /// <summary>
        /// Line 1 has blocks at both ends, line 2 only at its outer end (that sets the counting direction),
        /// and every fifth line is twice as wide, like the long marks of a ruler.
        /// </summary>
        private double WidthMm(int k, double radius)
        {
            bool nearInner = radius < _set.InnerRadiusMm + BlockLengthMm;
            bool nearOuter = radius > _set.OuterRadiusMm - BlockLengthMm;
            if (k == 0 && (nearInner || nearOuter)) return FirstLineBlockWidthMm;
            if (k == 1 && nearOuter) return SecondLineBlockWidthMm;
            return (k + 1) % 5 == 0 ? CountingLineWidthMm : LineWidthMm;
        }
    }
}
