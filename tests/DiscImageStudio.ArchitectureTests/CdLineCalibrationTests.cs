using DiscImageStudio.Cd;

/// <summary>
/// Round 4 (straight lines) on simulated discs: the line whose ends line up with the centre on the
/// "true" disc must remove the twist that the ruler rounds leave, and the drawn lines must lean by
/// exactly the twist they were given. Also on discs whose track ends before 57.5 mm, where the outer band
/// is cut short instead of refusing the disc.
/// </summary>
internal static class CdLineCalibrationTests
{
    internal static void Run()
    {
        DrawnTwistMatchesTheLineNumber(new CdRulerRecord(4, 25.137, 58.112, 359849, 359847));
        DrawnTwistMatchesTheLineNumber(new CdRulerRecord(4, 24.62, 56.90, 359849, 359847));
        (double, double)[] errors = [(0.00015, -0.0001), (-0.0002, -0.00018), (0.00008, 0.0002), (-0.00012, 0.00005)];
        CdDiscParameters[] truths =
        [
            new(25.137, 58.112, 359849),
            // Track ending before 57 mm: the ruler rounds lead here and the full 42-57 mm band no longer fits.
            new(24.62, 56.90, 359849),
            new(24.40, 56.75, 359849),
        ];
        foreach (CdDiscParameters truth in truths)
        {
            foreach ((double e0, double eR) in errors)
            {
                CdRulerRecord estimate = new(CdLinePlan.LineRound, truth.InnerRadiusMm + e0, truth.OuterRadiusMm + eR, 359849, 359847);
                CdLinePlan plan = new(estimate);
                double before = TwistSpreadDegrees(plan.Nominal, truth);
                Require(plan.OuterBand.OuterRadiusMm <= plan.Nominal.OutputOuterRadiusMm - CdLinePlan.OuterBandMarginMm + 1e-9
                    && plan.OuterBand.OuterRadiusMm <= CdLinePlan.OuterSet.OuterRadiusMm,
                    $"R={truth.OuterRadiusMm}: the outer band ends inside the written area ({plan.OuterBand.OuterRadiusMm:F3} mm)");
                double inner = Straightest(plan, truth, plan.InnerBand);
                double outer = Straightest(plan, truth, plan.OuterBand);
                Require(!CdLinePlan.IsNearEdge(inner) && !CdLinePlan.IsNearEdge(outer),
                    $"R={truth.OuterRadiusMm}: error ({e0}, {eR}) lies inside the line range");
                CdRulerRecord final = plan.Solve(inner, outer);
                double after = TwistSpreadDegrees(new CdLinePlan(final).Nominal, truth);
                Require(after < 1.5 && after < before, $"R={truth.OuterRadiusMm}: round 4 removes the twist: {before:F2} -> {after:F2} deg");
            }
        }
        Require(new CdLinePlan(new CdRulerRecord(4, 25.1, 58.1, 359849, 359847)).OuterBand == CdLinePlan.OuterSet,
            "a disc that reaches 57.5 mm keeps the full outer band (same disc as before)");
        bool refused = false;
        try { _ = new CdLinePlan(new CdRulerRecord(4, 24.0, 51.0, 359849, 359847)); }
        catch (ArgumentException) { refused = true; }
        Require(refused, "a written area too small for the outer band is refused");
        Require(CdCalibrationDiscs.Create(new CdRulerRecord(4, 25.1, 58.1, 359849, 359847)) is CdLinePlan, "round 4 is the line disc");
        Require(CdCalibrationDiscs.Create(new CdRulerRecord(3, 25.1, 58.1, 359849, 359847)) is CdRulerPlan, "round 3 is a ruler disc");
        Require(new CdRulerPlan(new CdRulerRecord(3, 25.1, 58.1, 359849, 359847))
            .Solve(new CdRulerChoice(8, 4), new CdRulerChoice(8, 4)).Round == 4, "round 3 leads to the line disc");
        Console.WriteLine("CD straight-line calibration tests passed.");
    }

    /// <summary>
    /// On a disc that matches the plan, line k sits at φ_k at the band start and leans by its twist times the
    /// band's growth; the centre line is radial. Checks the drawing (SampleGray), not only the formulas.
    /// </summary>
    private static void DrawnTwistMatchesTheLineNumber(CdRulerRecord record)
    {
        CdLinePlan plan = new(record);
        foreach (CdLineSet set in new[] { plan.InnerBand, plan.OuterBand })
        {
            foreach (int line in new[] { 1, 16, 31, 46, 61 })
            {
                foreach (double radius in new[] { set.InnerRadiusMm + 2.5, (set.InnerRadiusMm + set.OuterRadiusMm) / 2, set.OuterRadiusMm - 2.5 })
                {
                    double expected = set.AngleOffsetRadians + (line - 1) * 2 * Math.PI / CdLinePlan.LinesPerSet
                        - CdLinePlan.TwistOf(line) * (D(plan, set, radius) - D(plan, set, set.InnerRadiusMm));
                    double measured = LineAngle(plan, radius, expected, line);
                    Require(Math.Abs(Wrap(measured - expected)) < 0.004,
                        $"R={record.OuterRadiusMm} band {set.Id} line {line} at {radius} mm: drawn at {measured * 180 / Math.PI:F2} deg, expected {expected * 180 / Math.PI:F2}");
                }
            }
            double lean = D(plan, set, set.OuterRadiusMm) - D(plan, set, set.InnerRadiusMm);
            Require(Math.Abs(lean - 1) < 0.02, $"R={record.OuterRadiusMm} band {set.Id}: one unit of twist leans the line one radian ({lean:F4})");
        }
    }

    /// <summary>∂θ/∂t along the band's direction at a radius.</summary>
    private static double D(CdLinePlan plan, CdLineSet set, double radius)
    {
        (double d0, double dR) = plan.ThetaGradient(Progress(plan.Nominal, radius));
        (double i, double o) = set.Id == CdLinePlan.InnerSet.Id ? plan.InnerDirection : plan.OuterDirection;
        return d0 * i + dR * o;
    }

    /// <summary>Mean angle of the dark bytes within a third of a spacing of the expected angle, over one turn.</summary>
    private static double LineAngle(CdLinePlan plan, double radius, double expected, int line)
    {
        CdDiscParameters disc = plan.Nominal;
        long first = (long)(Progress(disc, radius) * disc.GeometryBytes);
        long turn = (long)(2 * Math.PI * radius / disc.LinearVelocityMmPerSecond * 75 * CdDiscParameters.BytesPerSector);
        double window = 2 * Math.PI / CdLinePlan.LinesPerSet / 3;
        double sin = 0, cos = 0;
        for (long position = first; position < first + turn; position += 3)
        {
            double theta = disc.PolarFromByte(position).ThetaRadians;
            if (Math.Abs(Wrap(theta - expected)) > window || plan.SampleGray(position) != 0) continue;
            sin += Math.Sin(theta);
            cos += Math.Cos(theta);
        }
        Require(sin != 0 || cos != 0, $"line {line} is drawn near {radius} mm");
        return Math.Atan2(sin, cos);
    }

    private static double Straightest(CdLinePlan plan, CdDiscParameters truth, CdLineSet set)
    {
        double pa = Progress(truth, set.InnerRadiusMm), pb = Progress(truth, set.OuterRadiusMm);
        double Twist(CdDiscParameters h) => Math.Abs(Theta(h, pb) - Theta(h, pa) - (Theta(truth, pb) - Theta(truth, pa)));
        return Enumerable.Range(1, CdLinePlan.LinesPerSet).MinBy(line => Twist(plan.HypothesisFor(set.Id, line)));
    }

    private static double TwistSpreadDegrees(CdDiscParameters estimate, CdDiscParameters truth)
    {
        double min = double.MaxValue, max = double.MinValue;
        for (int i = 0; i <= 200; i++)
        {
            double p = Progress(truth, 26 + 31.0 * i / 200);
            double error = Theta(estimate, p) - Theta(truth, p);
            min = Math.Min(min, error);
            max = Math.Max(max, error);
        }
        return (max - min) * 180 / Math.PI;
    }

    private static double Theta(CdDiscParameters disc, double progress) =>
        disc.PolarFromByte((long)(progress * disc.GeometryBytes)).ThetaRadians;

    private static double Progress(CdDiscParameters disc, double radius) =>
        (radius * radius - disc.InnerRadiusMm * disc.InnerRadiusMm)
        / (disc.OuterRadiusMm * disc.OuterRadiusMm - disc.InnerRadiusMm * disc.InnerRadiusMm);

    private static double Wrap(double angle)
    {
        double wrapped = angle % (2 * Math.PI);
        return wrapped > Math.PI ? wrapped - 2 * Math.PI : wrapped < -Math.PI ? wrapped + 2 * Math.PI : wrapped;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("CdLineCalibrationTests: " + message);
    }
}
