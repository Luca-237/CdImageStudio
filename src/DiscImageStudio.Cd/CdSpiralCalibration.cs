using System.Globalization;

namespace DiscImageStudio.Cd;

/// <summary>
/// Photo calibration disc. Every calibration disc draws one big shape, a half-moon (a dark half disc with a
/// thin dark wedge that tells which way round the photo is). Drawn with the right geometry the edge between
/// dark and light is a straight line through the centre; with a wrong geometry the shape winds into a swirl,
/// and how fast it winds at each radius tells how far the guessed track is from the real one there. The
/// phone photo of the disc is measured by <see cref="CdPhotoAnalyzer"/>; nobody counts anything.
/// <para>Round 1 (search) covers the whole range of 80 minute CD-R: its inner zone (26 to 40 mm) and outer
/// zone (41.4 mm to the end) are drawn with a guess that sweeps from 0.6 mm too small to 0.6 mm too large, so
/// somewhere in each zone the swirl slows down and straightens. Rounds 2 and later (fine) draw the half-moon
/// over the whole disc with the current guess; each millimetre ring is drawn inverted with respect to its
/// neighbours, which lets the analysis tell the drawing from reflections in the photo.</para>
/// See docs/CALIBRACION_FOTO.md.
/// </summary>
public sealed class CdSpiralPlan : ICdCalibrationDisc
{
    public const int SearchRound = 1;
    public const int FineRound = 2;

    public const double InnerZoneStartMm = 25.8, InnerZoneEndMm = 40.2;
    public const double OuterZoneStartMm = 41.4, PreferredOuterEndMm = 57.6;

    /// <summary>Half range of the search sweep, as local radius offset: inner zone, outer zone.</summary>
    public const double InnerSweepMm = 0.6, OuterSweepMm = 0.7;

    /// <summary>Width of the inverted rings of a fine disc.</summary>
    public const double FlipWidthMm = 1.0;

    /// <summary>
    /// Thin dark circles every 2 mm on a fine disc, in the middle of an inverted ring (away from where the
    /// half-moon flips, whose edge would be mistaken for them). A faint half-moon averages to the same grey around
    /// every circle, so on its own it shows no circular edge; these give the photo analysis the disc centre (a
    /// tilted camera moves it ring by ring) and the exact scale. A search disc has none: they would hide the
    /// places where its swirl straightens.
    /// </summary>
    public const double GuideSpacingMm = 2.0, GuideWidthMm = 0.15;

    /// <summary>Dark arcs of the half-moon, as fractions of a turn: the half disc and the orientation wedge.</summary>
    internal static readonly (double Start, double End)[] DarkArcs = [(0.0, 0.42), (0.55, 0.62)];

    private const byte Dark = 0;
    private const byte Light = 255;

    private readonly double _r0Squared, _radiusSquaredRange, _scale;
    private readonly Zone[] _zones;

    public CdSpiralPlan(CdRulerRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Record = record;
        Nominal = new CdDiscParameters(record.InnerRadiusMm, record.OuterRadiusMm, record.Sectors,
            UsableSectors: record.UsableSectors);
        Nominal.Validate();
        _r0Squared = record.InnerRadiusMm * record.InnerRadiusMm;
        _radiusSquaredRange = (record.OuterRadiusMm * record.OuterRadiusMm) - _r0Squared;
        _scale = 2.0 * TrackLengthMm(record.Sectors) / _radiusSquaredRange;
        OuterEndMm = Math.Min(PreferredOuterEndMm, Nominal.OutputOuterRadiusMm - 0.25);
        if (OuterEndMm < OuterZoneStartMm + 8.0)
            throw new ArgumentException("The written area of this disc ends too close to the centre for a calibration disc.",
                nameof(record));
        _zones = IsSearch
            ?
            [
                Zone.Sweep(InnerZoneStartMm, InnerZoneEndMm, InnerSweepMm),
                Zone.Sweep(OuterZoneStartMm, OuterEndMm, OuterSweepMm),
            ]
            : [Zone.Straight(InnerZoneStartMm, OuterEndMm, FlipWidthMm)];
        List<double> guides = [];
        if (IsSearch)
        {
            // One in the middle of each zone, for the centre of a tilted photo: hides only a sliver of the swirl.
            guides.Add((InnerZoneStartMm + InnerZoneEndMm) / 2);
            guides.Add((OuterZoneStartMm + OuterEndMm) / 2);
        }
        else
            for (double radius = InnerZoneStartMm + GuideOffsetMm; radius < OuterEndMm - 1.0; radius += GuideSpacingMm)
                guides.Add(radius);
        GuideRadii = guides;
    }

    private const double GuideOffsetMm = GuideSpacingMm + (FlipWidthMm / 2);

    /// <summary>Guessed radii of the thin guide circles.</summary>
    public IReadOnlyList<double> GuideRadii { get; }

    public CdRulerRecord Record { get; }

    public CdDiscParameters Nominal { get; }

    public bool IsSearch => Record.Round <= SearchRound;

    /// <summary>Guessed radius where the drawing ends.</summary>
    public double OuterEndMm { get; }

    /// <summary>Length of the whole track (all sectors) at the standard scanning speed, in millimetres.</summary>
    public static double TrackLengthMm(long sectors) => sectors / 75.0 * CdDiscParameters.StandardLinearVelocityMmPerSecond;

    public byte SampleGray(long position)
    {
        double guessRadius = GuessRadius((double)position / Nominal.GeometryBytes);
        foreach (Zone zone in _zones)
        {
            if (guessRadius < zone.Start || guessRadius >= zone.End) continue;
            if (IsSearch && (Math.Abs(guessRadius - GuideRadii[0]) < GuideWidthMm / 2 || Math.Abs(guessRadius - GuideRadii[1]) < GuideWidthMm / 2))
                return Dark;
            if (!IsSearch && guessRadius > zone.Start + GuideOffsetMm - 1 && guessRadius < OuterEndMm - 1.0
                && Math.Abs(Math.IEEERemainder(guessRadius - zone.Start - GuideOffsetMm, GuideSpacingMm)) < GuideWidthMm / 2)
                return Dark;
            bool dark = IsDarkAngle(_scale * zone.Phase(guessRadius));
            if (zone.Flipped(guessRadius)) dark = !dark;
            return dark ? Dark : Light;
        }
        // A search disc is dark between the zones and after the drawing: sharp circles for the photo's centre.
        return IsSearch && ((guessRadius >= InnerZoneEndMm && guessRadius < OuterZoneStartMm) || guessRadius >= OuterEndMm)
            ? Dark : Light;
    }

    /// <summary>Radius of the guessed track at a fraction of the geometry.</summary>
    public double GuessRadius(double progress) => Math.Sqrt(_r0Squared + (progress * _radiusSquaredRange));

    /// <summary>Fraction of the geometry at a radius of the guessed track.</summary>
    public double GuessProgress(double radiusMm) => ((radiusMm * radiusMm) - _r0Squared) / _radiusSquaredRange;

    /// <summary>
    /// Angle the shape is drawn at, for the byte at <paramref name="progress"/>, up to a constant per zone;
    /// NaN outside the drawn zones.
    /// </summary>
    public double DrawnAngle(double progress, out int zoneIndex)
    {
        double guessRadius = GuessRadius(progress);
        for (zoneIndex = 0; zoneIndex < _zones.Length; zoneIndex++)
        {
            Zone zone = _zones[zoneIndex];
            if (guessRadius >= zone.Start && guessRadius < zone.End) return _scale * zone.Phase(guessRadius);
        }
        zoneIndex = -1;
        return double.NaN;
    }

    /// <summary>Radius the drawing assumes for the byte at <paramref name="progress"/>; NaN outside the zones.</summary>
    public double DrawnRadius(double progress)
    {
        double guessRadius = GuessRadius(progress);
        foreach (Zone zone in _zones)
            if (guessRadius >= zone.Start && guessRadius < zone.End) return guessRadius + zone.Offset(guessRadius);
        return double.NaN;
    }

    /// <summary>+1 or -1: whether the ring at this guessed radius is drawn inverted (fine discs only).</summary>
    public int FlipSign(double guessRadius)
    {
        foreach (Zone zone in _zones)
            if (guessRadius >= zone.Start && guessRadius < zone.End) return zone.Flipped(guessRadius) ? -1 : 1;
        return 1;
    }

    public static bool IsDarkAngle(double angle)
    {
        double turn = angle / (2.0 * Math.PI);
        turn -= Math.Floor(turn);
        foreach ((double start, double end) in DarkArcs)
            if (turn >= start && turn < end) return true;
        return false;
    }

    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"{(IsSearch ? "search" : "fine")} photo disc, round {Record.Round}: guess {Record.InnerRadiusMm:F6} / {Record.OuterRadiusMm:F6} mm, "
        + $"{Record.Sectors} sectors, drawn from {InnerZoneStartMm} to {OuterEndMm:F2} mm");

    /// <summary>
    /// A drawn zone. The drawing assumes the track at guessed radius r sits at r + offset(r), with an offset
    /// linear in r, so the drawn angle has a closed form: d(angle)/dr = scale * r / (r + offset(r)).
    /// </summary>
    private sealed class Zone
    {
        private readonly double _alpha, _k, _flipWidth, _base;

        private Zone(double start, double end, double alpha, double beta, double flipWidth)
        {
            Start = start;
            End = end;
            _alpha = alpha;
            _k = 1.0 + beta;
            _flipWidth = flipWidth;
            _base = Primitive(start);
        }

        public double Start { get; }

        public double End { get; }

        public static Zone Sweep(double start, double end, double halfRange)
        {
            double beta = 2.0 * halfRange / (end - start);
            return new Zone(start, end, -halfRange - (beta * start), beta, 0);
        }

        public static Zone Straight(double start, double end, double flipWidth) => new(start, end, 0, 0, flipWidth);

        public double Offset(double r) => _alpha + ((_k - 1.0) * r);

        public double Phase(double r) => Primitive(r) - _base;

        public bool Flipped(double r) => _flipWidth > 0 && ((long)Math.Floor((r - Start) / _flipWidth) & 1) == 1;

        private double Primitive(double r) => _alpha == 0
            ? r / _k
            : (r - (_alpha / _k * Math.Log((_k * r) + _alpha))) / _k;
    }
}
