using System.Numerics;
using DiscImageStudio.Cd;

/// <summary>
/// Simulates ruler discs on a known "true" disc: the crispest cell of each zone (highest spoke
/// coherence) must lead the three rounds to the true radii.
/// </summary>
internal static class CdRulerCalibrationTests
{
    internal static void Run()
    {
        CdDiscParameters truth = new(25.137, 58.112, 359849);
        CdRulerRecord record = new(1, 24.9, 57.8, 359849, null);
        for (int round = 1; round <= 3; round++)
        {
            CdRulerPlan plan = new(record with { Round = round });
            Require(plan.Cells.Count == 2 * plan.Spec.CellsPerZone, $"round {round} has every cell");
            CdRulerChoice inner = Crispest(plan, truth, plan.Spec.InnerZone.Id);
            CdRulerChoice outer = Crispest(plan, truth, plan.Spec.OuterZone.Id);
            Require(!plan.IsNearEdge(plan.Spec.InnerZone.Id, inner) && !plan.IsNearEdge(plan.Spec.OuterZone.Id, outer),
                $"round {round}: the true value lies inside the tested range");
            record = plan.Solve(inner, outer);
        }
        Require(Math.Abs(record.InnerRadiusMm - truth.InnerRadiusMm) < 0.0003
            && Math.Abs(record.OuterRadiusMm - truth.OuterRadiusMm) < 0.0003,
            $"three rounds reach the true radii (got {record.InnerRadiusMm:F6}/{record.OuterRadiusMm:F6})");

        CdRulerPlan first = new(new CdRulerRecord(1, 24.9, 57.8, 359849, null));
        Require(CdRulerRecord.FromJson(first.Record.ToJson()) == first.Record, "ruler record round-trips through JSON");
        long marker = first.Nominal.GeometryBytes / 2;
        Require(first.SampleGray(marker) == first.SampleGray(marker), "sampling is deterministic");
        Console.WriteLine("CD ruler calibration tests passed.");
    }

    private static CdRulerChoice Crispest(CdRulerPlan plan, CdDiscParameters truth, string zone)
    {
        CdRulerCell best = plan.Cells.Where(c => c.Zone == zone).MaxBy(c => Coherence(plan, truth, c))!;
        return new CdRulerChoice(best.Ring, best.Sector);
    }

    /// <summary>How sharply the cell's spokes survive on the true disc (1 = perfectly radial).</summary>
    private static double Coherence(CdRulerPlan plan, CdDiscParameters truth, CdRulerCell cell)
    {
        double radius = cell.LocalRadiusMm - cell.OffsetMm;
        double height = 0.15;
        long first = ByteAt(plan.Nominal, radius - height / 2), end = ByteAt(plan.Nominal, radius + height / 2);
        Complex sum = Complex.Zero;
        int count = 0;
        double width = 2 * Math.PI / plan.Spec.SectorsPerRing;
        for (int i = 0; i < 3000; i++)
        {
            long position = first + (end - first) * i / 3000;
            if (plan.Spec.SectorsPerRing > 1)
            {
                double angle = plan.Nominal.PolarFromByte(position).ThetaRadians % (2 * Math.PI);
                if (angle < 0) angle += 2 * Math.PI;
                if ((int)(angle / width) != cell.Sector - 1) continue;
            }
            double error = cell.Hypothesis.PolarFromByte(position).ThetaRadians - truth.PolarFromByte(position).ThetaRadians;
            sum += Complex.FromPolarCoordinates(1, cell.Spokes * error);
            count++;
        }
        return count == 0 ? 0 : sum.Magnitude / count;
    }

    private static long ByteAt(CdDiscParameters disc, double radius) =>
        (long)((radius * radius - disc.InnerRadiusMm * disc.InnerRadiusMm)
            / (disc.OuterRadiusMm * disc.OuterRadiusMm - disc.InnerRadiusMm * disc.InnerRadiusMm) * disc.GeometryBytes);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("CdRulerCalibrationTests: " + message);
    }
}
