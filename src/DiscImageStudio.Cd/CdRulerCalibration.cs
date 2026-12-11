using System.Globalization;
using System.Text.Json;

namespace DiscImageStudio.Cd;

/// <summary>
/// Ruler calibration: every ring (or ring sector) of a zone is drawn with a different
/// hypothesis of the local track radius. Only the hypothesis that matches the real disc
/// draws straight, crisp spokes; the user reports the crispest cell of each zone and the
/// two answers determine the inner and outer radius. See docs/CALIBRACION_REGLA.md.
/// </summary>
public sealed record CdRulerZone(string Id, double InnerRadiusMm, double OuterRadiusMm, double OffsetRangeMm);

public sealed record CdRulerRoundSpec(
    int Round,
    int RingsPerZone,
    int SectorsPerRing,
    double RingFill,
    CdRulerZone InnerZone,
    CdRulerZone OuterZone)
{
    /// <summary>Spokes are never finer than this, so they stay visible on the disc.</summary>
    public const double MinimumSpokePeriodMm = 0.5;

    /// <summary>Spoke phase twist between neighbouring hypotheses (1.5π keeps neighbours clearly blurred).</summary>
    public const double PhaseTwistAtStep = 1.5 * Math.PI;

    public int CellsPerZone => RingsPerZone * SectorsPerRing;

    public static CdRulerRoundSpec ForRound(int round) => round switch
    {
        1 => new(1, 32, 1, 0.7, new("A", 26, 37, 0.62), new("B", 45, 56, 0.88)),
        // Ranges leave room for reading the neighbouring ring in the previous round (simulated, see docs).
        2 => new(2, 48, 1, 0.7, new("A", 26, 37, 0.12), new("B", 45, 56, 0.16)),
        3 => new(3, 16, 8, 0.7, new("A", 26, 37, 0.012), new("B", 45, 56, 0.016)),
        _ => throw new ArgumentOutOfRangeException(nameof(round), "Ruler calibration has rounds 1, 2 and 3."),
    };
}

public sealed record CdRulerCell(
    string Zone,
    int Ring,
    int Sector,
    int Index,
    double OffsetMm,
    double CenterProgress,
    double LocalRadiusMm,
    int Spokes,
    CdDiscParameters Hypothesis);

/// <summary>What the user saw: the crispest ring (1 = innermost of the zone) and sector (1 = one tick).</summary>
public sealed record CdRulerChoice(double Ring, int Sector = 1);

/// <summary>Everything needed to rebuild a ruler disc exactly; saved next to the burned track.</summary>
public sealed record CdRulerRecord(int Round, double InnerRadiusMm, double OuterRadiusMm, long Sectors, long? UsableSectors)
{
    public const string FileSuffix = ".ruler.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static CdRulerRecord FromJson(string json) =>
        JsonSerializer.Deserialize<CdRulerRecord>(json, JsonOptions)
        ?? throw new InvalidDataException("Empty ruler calibration record.");

    public void Save(string path) => File.WriteAllText(path, ToJson());

    public static CdRulerRecord Load(string path) => FromJson(File.ReadAllText(path));
}

public sealed class CdRulerPlan : ICdCalibrationDisc
{
    private const byte Dark = 0;
    private const byte Light = 255;

    /// <summary>Angular blank between sectors, so neighbouring hypotheses never touch.</summary>
    private const double SectorGapRadians = 3.0 * Math.PI / 180.0;

    /// <summary>Width of one label tick, at the label band.</summary>
    private const double TickRadians = 1.5 * Math.PI / 180.0;

    public const int RingsPerGroup = 5;

    /// <summary>Extra space between groups of rings, holding a dark marker band.</summary>
    private const double GroupGapMm = 0.4;

    private const double MarkerMm = 0.2;

    private readonly Region[] _regions;
    private readonly long[] _regionStarts;

    public CdRulerPlan(CdRulerRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        Record = record;
        Spec = CdRulerRoundSpec.ForRound(record.Round);
        Nominal = new CdDiscParameters(record.InnerRadiusMm, record.OuterRadiusMm, record.Sectors,
            ImageOuterRadiusMm: record.OuterRadiusMm, UsableSectors: record.UsableSectors);
        Nominal.Validate();
        if (Spec.OuterZone.OuterRadiusMm >= Nominal.OutputOuterRadiusMm)
            throw new ArgumentException("The outer zone must end inside the written area of the disc.");

        List<CdRulerCell> cells = [];
        List<Region> regions = [];
        foreach (CdRulerZone zone in new[] { Spec.InnerZone, Spec.OuterZone })
            BuildZone(zone, cells, regions);
        Cells = cells;
        _regions = [.. regions.OrderBy(region => region.Start)];
        _regionStarts = [.. _regions.Select(region => region.Start)];
    }

    public CdRulerRecord Record { get; }

    public CdRulerRoundSpec Spec { get; }

    /// <summary>Current best geometry; sector membership and labels are drawn with it.</summary>
    public CdDiscParameters Nominal { get; }

    public IReadOnlyList<CdRulerCell> Cells { get; }

    /// <summary>Logical CD-DA gray value for a byte position: thread-safe and order-independent.</summary>
    public byte SampleGray(long position)
    {
        int index = Array.BinarySearch(_regionStarts, position);
        if (index < 0) index = ~index - 1;
        if (index < 0) return Light;
        Region region = _regions[index];
        if (position >= region.End) return Light;
        switch (region.Kind)
        {
            case RegionKind.Marker:
                return Dark;
            case RegionKind.Label:
                return LabelTick(Nominal.PolarFromByte(position).ThetaRadians) ? Dark : Light;
            default:
                CdRulerCell cell = region.Ring![0];
                if (Spec.SectorsPerRing > 1)
                {
                    double angle = Wrap(Nominal.PolarFromByte(position).ThetaRadians);
                    double width = 2 * Math.PI / Spec.SectorsPerRing;
                    int sector = Math.Min(Spec.SectorsPerRing - 1, (int)(angle / width));
                    double within = angle - sector * width;
                    if (within < SectorGapRadians / 2 || within > width - SectorGapRadians / 2) return Light;
                    cell = region.Ring[sector];
                }
                double theta = cell.Hypothesis.PolarFromByte(position).ThetaRadians;
                double phase = theta * cell.Spokes / (2 * Math.PI);
                return phase - Math.Floor(phase) < 0.5 ? Dark : Light;
        }
    }

    public CdRulerCell Find(string zone, CdRulerChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        int ring = (int)Math.Round(choice.Ring, MidpointRounding.AwayFromZero);
        CdRulerCell? cell = Cells.SingleOrDefault(c => c.Zone == zone && c.Ring == ring && c.Sector == choice.Sector);
        return cell ?? throw new ArgumentOutOfRangeException(nameof(choice),
            $"Zone {zone} has rings 1..{Spec.RingsPerZone} and sectors 1..{Spec.SectorsPerRing}.");
    }

    /// <summary>
    /// Solves the inner and outer radius from the crispest cell of each zone. A fractional ring
    /// (e.g. 12.5, "between 12 and 13") interpolates the tested radius, only for unsectored rounds.
    /// </summary>
    public CdRulerRecord Solve(CdRulerChoice inner, CdRulerChoice outer)
    {
        (double pa, double ra) = Tested(Spec.InnerZone.Id, inner);
        (double pb, double rb) = Tested(Spec.OuterZone.Id, outer);
        // Area model: r(p)² = (1 - p)·r0² + p·R².
        double a11 = 1 - pa, a12 = pa, a21 = 1 - pb, a22 = pb;
        double b1 = ra * ra, b2 = rb * rb;
        double det = a11 * a22 - a12 * a21;
        double x = (b1 * a22 - a12 * b2) / det;
        double y = (a11 * b2 - a21 * b1) / det;
        if (!(x > 0) || !(y > x))
            throw new InvalidOperationException("The chosen rings do not describe a valid disc; check the ring numbers.");
        return Record with { Round = Math.Min(Record.Round + 1, CdLinePlan.LineRound), InnerRadiusMm = Math.Sqrt(x), OuterRadiusMm = Math.Sqrt(y) };
    }

    /// <summary>
    /// True when the choice is one of the two outermost cells of its zone: the real value may lie
    /// outside this round's range, so the round should be repeated rather than trusted.
    /// </summary>
    public bool IsNearEdge(string zone, CdRulerChoice choice)
    {
        int index = Find(zone, choice).Index;
        return index <= 1 || index >= Spec.CellsPerZone - 2;
    }

    private (double Progress, double Radius) Tested(string zone, CdRulerChoice choice)
    {
        if (Spec.SectorsPerRing > 1 || choice.Ring == Math.Floor(choice.Ring))
        {
            CdRulerCell cell = Find(zone, choice);
            return (cell.CenterProgress, cell.LocalRadiusMm);
        }
        CdRulerCell low = Find(zone, new CdRulerChoice(Math.Floor(choice.Ring)));
        CdRulerCell high = Find(zone, new CdRulerChoice(Math.Ceiling(choice.Ring)));
        double t = choice.Ring - Math.Floor(choice.Ring);
        return (low.CenterProgress + t * (high.CenterProgress - low.CenterProgress),
            low.LocalRadiusMm + t * (high.LocalRadiusMm - low.LocalRadiusMm));
    }

    private void BuildZone(CdRulerZone zone, List<CdRulerCell> cells, List<Region> regions)
    {
        int rings = Spec.RingsPerZone, sectors = Spec.SectorsPerRing, count = Spec.CellsPerZone;
        bool labelled = sectors > 1;
        double labelHeight = labelled ? 0.8 : 0;
        double start = zone.InnerRadiusMm + labelHeight;
        int groups = (rings + RingsPerGroup - 1) / RingsPerGroup;
        double slot = (zone.OuterRadiusMm - start - (groups - 1) * GroupGapMm) / rings;
        double height = slot * Spec.RingFill;
        double step = count > 1 ? 2 * zone.OffsetRangeMm / (count - 1) : 0;
        double r0 = Nominal.InnerRadiusMm, r1 = Nominal.OuterRadiusMm;

        if (labelled)
            regions.Add(new(ByteAt(zone.InnerRadiusMm + 0.1), ByteAt(zone.InnerRadiusMm + labelHeight - 0.2),
                RegionKind.Label, null));

        for (int ring = 1; ring <= rings; ring++)
        {
            double lo = start + (ring - 1) * slot + (ring - 1) / RingsPerGroup * GroupGapMm;
            double hi = lo + height;
            long first = ByteAt(lo), end = ByteAt(hi);
            double centerProgress = (first + end) / 2.0 / Nominal.GeometryBytes;
            CdRulerCell[] ringCells = new CdRulerCell[sectors];
            for (int sector = 1; sector <= sectors; sector++)
            {
                int index = (ring - 1) * sectors + (sector - 1);
                double offset = -zone.OffsetRangeMm + index * step;
                double nominalRadius = Nominal.RadiusFromByte((first + end) / 2);
                double tested = nominalRadius + offset;
                CdDiscParameters hypothesis = zone.Id == Spec.InnerZone.Id
                    ? Nominal with { InnerRadiusMm = SolveInner(tested, centerProgress, r1) }
                    : Nominal with { OuterRadiusMm = SolveOuter(tested, centerProgress, r0) };
                hypothesis.Validate();
                int spokes = SpokesFor(step, height, lo, (lo + hi) / 2);
                CdRulerCell cell = new(zone.Id, ring, sector, index, offset, centerProgress, tested, spokes, hypothesis);
                ringCells[sector - 1] = cell;
                cells.Add(cell);
            }
            regions.Add(new(first, end, RegionKind.Ring, ringCells));
            // Rings come in groups of five separated by a dark band, like the long marks of a ruler.
            if (ring % RingsPerGroup == 0 && ring < rings)
            {
                double middle = lo + slot + GroupGapMm / 2;
                regions.Add(new(ByteAt(middle - MarkerMm / 2), ByteAt(middle + MarkerMm / 2), RegionKind.Marker, null));
            }
        }
    }

    private int SpokesFor(double step, double ringHeightMm, double innerRadiusMm, double radiusMm)
    {
        double pitch = Math.PI * (Nominal.OuterRadiusMm * Nominal.OuterRadiusMm
            - Nominal.InnerRadiusMm * Nominal.InnerRadiusMm)
            / (Nominal.TotalTimeSeconds * Nominal.LinearVelocityMmPerSecond);
        // Twist across a ring of N turns for a radius error δ: 2π·N·δ/r (radians).
        double turns = ringHeightMm / pitch;
        double twistPerSpoke = step > 0 ? 2 * Math.PI * turns * step / radiusMm : 0;
        int wanted = twistPerSpoke > 0 ? (int)Math.Round(CdRulerRoundSpec.PhaseTwistAtStep / twistPerSpoke) : 4;
        int visible = (int)(2 * Math.PI * innerRadiusMm / CdRulerRoundSpec.MinimumSpokePeriodMm);
        int perSectorMinimum = 4 * Spec.SectorsPerRing;
        return Math.Clamp(wanted, perSectorMinimum, Math.Max(perSectorMinimum, visible));
    }

    private bool LabelTick(double theta)
    {
        // Sector k shows k ticks near its start, so the count reads the same from either side of the disc.
        double angle = Wrap(theta);
        double width = 2 * Math.PI / Spec.SectorsPerRing;
        int sector = Math.Min(Spec.SectorsPerRing - 1, (int)(angle / width));
        double within = angle - sector * width - SectorGapRadians;
        if (within < 0) return false;
        int tick = (int)(within / (2 * TickRadians));
        return tick <= sector && within - tick * 2 * TickRadians < TickRadians;
    }

    private long ByteAt(double radiusMm)
    {
        double r0 = Nominal.InnerRadiusMm, r1 = Nominal.OuterRadiusMm;
        double progress = (radiusMm * radiusMm - r0 * r0) / (r1 * r1 - r0 * r0);
        return (long)Math.Round(Math.Clamp(progress, 0, 1) * Nominal.GeometryBytes);
    }

    private static double SolveInner(double radius, double progress, double outer) =>
        Math.Sqrt((radius * radius - progress * outer * outer) / (1 - progress));

    private static double SolveOuter(double radius, double progress, double inner) =>
        Math.Sqrt((radius * radius - (1 - progress) * inner * inner) / progress);

    private static double Wrap(double angle)
    {
        double wrapped = angle % (2 * Math.PI);
        return wrapped < 0 ? wrapped + 2 * Math.PI : wrapped;
    }

    public string Describe()
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Round {Spec.Round}: r0={Nominal.InnerRadiusMm:F6} r1={Nominal.OuterRadiusMm:F6} sectors={Nominal.Sectors}");
        foreach (CdRulerZone zone in new[] { Spec.InnerZone, Spec.OuterZone })
        {
            var zoneCells = Cells.Where(c => c.Zone == zone.Id).ToArray();
            text.AppendLine(CultureInfo.InvariantCulture,
                $"Zone {zone.Id}: {zone.InnerRadiusMm}-{zone.OuterRadiusMm} mm, {Spec.RingsPerZone} rings x {Spec.SectorsPerRing} sectors, "
                + $"offset ±{zone.OffsetRangeMm} mm, step {(zoneCells.Length > 1 ? zoneCells[1].OffsetMm - zoneCells[0].OffsetMm : 0):F6} mm, "
                + $"spokes {zoneCells.Min(c => c.Spokes)}-{zoneCells.Max(c => c.Spokes)}");
        }
        return text.ToString();
    }

    private enum RegionKind { Ring, Marker, Label }

    private sealed record Region(long Start, long End, RegionKind Kind, CdRulerCell[]? Ring);
}
