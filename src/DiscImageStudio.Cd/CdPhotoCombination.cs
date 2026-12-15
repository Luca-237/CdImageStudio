namespace DiscImageStudio.Cd;

/// <summary>What one precisely measured photo of a fine disc said about the batch's track radii.</summary>
public readonly record struct CdPhotoMeasure(double InnerRadiusMm, double OuterRadiusMm, double UncertaintyDegrees);

/// <summary>The track radii a batch's fine discs say together, and how many of their photos agreed.</summary>
public readonly record struct CdCombinedMeasure(double InnerRadiusMm, double OuterRadiusMm, double UncertaintyDegrees, int Used);

/// <summary>What to do after a photo: draw the next test disc, take another photo of the same one, or stop.</summary>
public enum CdPhotoStep
{
    NextDisc,
    AnotherPhoto,
    Done,
}

/// <summary>
/// The decision after a photo, with the radii to keep: those of the next disc, the same disc's (another photo), or
/// the batch's (done). TwistDegrees is how far the measured disc was from straight, UncertaintyDegrees how sure
/// the photos together are.
/// </summary>
public readonly record struct CdPhotoDecision(CdPhotoStep Step, double InnerRadiusMm, double OuterRadiusMm, double TwistDegrees,
    double UncertaintyDegrees, int PhotosCombined);

/// <summary>
/// Every fine disc of a batch measures the same track, whatever guess it was drawn with: a photo with glare or
/// little contrast can be some tens of degrees off, but its uncertainty says so. The precise photos of a batch
/// are averaged, each by how sure it is (1 / uncertainty²); a photo that disagrees with the rest by more than
/// its uncertainty allows is left out, the least sure first.
/// </summary>
public static class CdPhotoCombination
{
    /// <summary>
    /// The uncertainty a photo reports counts its samples as more tied together than they are: measured against
    /// simulated discs, a photo is usually off by a sixth of it. Two photos disagree when they are further apart
    /// than this share of their joined uncertainty (about three times what they are usually off), and never
    /// when they are within <see cref="AlwaysAgreeDegrees"/>.
    /// </summary>
    private const double DisagreeShare = 0.5;

    private const double AlwaysAgreeDegrees = 10;

    private const double MinUncertaintyDegrees = 1;

    /// <summary>A fine disc twisted less than this, measured precisely, finishes the calibration.</summary>
    public const double DoneTwistDegrees = 45;

    /// <summary>
    /// Photos together less sure than this (in the photo's own uncertainty, see <see cref="DisagreeShare"/>) ask
    /// for another photo of the same disc before finishing: in simulation, photos past it have much glare or
    /// little contrast and are often 15 to 25 degrees off.
    /// </summary>
    public const double SureEnoughDegrees = 150;

    /// <summary>Photos of one disc after which it finishes however sure they are.</summary>
    public const int MaxPhotosPerDisc = 3;

    /// <summary>
    /// What follows a photo of <paramref name="disc"/>. A search disc, or a photo measured only roughly, leads
    /// to the next disc drawn with what it measured. A precise photo of a fine disc is combined with the earlier
    /// precise ones of the batch (<paramref name="earlier"/>, each with the round of its disc): when the disc was
    /// nearly straight that finishes, unless the photos are not sure enough yet and this disc has room for
    /// another photo.
    /// </summary>
    public static CdPhotoDecision Decide(CdRulerRecord disc, CdPhotoResult result, IReadOnlyList<(int Round, CdPhotoMeasure Measure)> earlier)
    {
        ArgumentNullException.ThrowIfNull(disc);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(earlier);
        if (disc.Round <= CdSpiralPlan.SearchRound || !result.PreciseFit)
            return new CdPhotoDecision(CdPhotoStep.NextDisc, result.InnerRadiusMm, result.OuterRadiusMm, result.MeasuredTwistDegrees,
                result.UncertaintyDegrees, 1);
        List<CdPhotoMeasure> measures = [.. earlier.Select(e => e.Measure), new(result.InnerRadiusMm, result.OuterRadiusMm, result.UncertaintyDegrees)];
        CdCombinedMeasure combined = Combine(measures, disc.Sectors);
        // Alone, the photo's own reading of the twist stands; combined, the twist of the combined radii.
        double twist = earlier.Count == 0
            ? result.MeasuredTwistDegrees
            : CdPhotoAnalyzer.TwistBetween(disc.InnerRadiusMm, disc.OuterRadiusMm, combined.InnerRadiusMm, combined.OuterRadiusMm, disc.Sectors);
        if (twist > DoneTwistDegrees)
            return new CdPhotoDecision(CdPhotoStep.NextDisc, combined.InnerRadiusMm, combined.OuterRadiusMm, twist,
                combined.UncertaintyDegrees, combined.Used);
        int photosOfThisDisc = earlier.Count(e => e.Round == disc.Round) + 1;
        if (combined.UncertaintyDegrees > SureEnoughDegrees && photosOfThisDisc < MaxPhotosPerDisc)
            return new CdPhotoDecision(CdPhotoStep.AnotherPhoto, disc.InnerRadiusMm, disc.OuterRadiusMm, twist,
                combined.UncertaintyDegrees, combined.Used);
        return new CdPhotoDecision(CdPhotoStep.Done, combined.InnerRadiusMm, combined.OuterRadiusMm, twist, combined.UncertaintyDegrees,
            combined.Used);
    }

    public static CdCombinedMeasure Combine(IReadOnlyList<CdPhotoMeasure> measures, long sectors)
    {
        ArgumentNullException.ThrowIfNull(measures);
        if (measures.Count == 0) throw new ArgumentException("No measures to combine.", nameof(measures));
        List<CdPhotoMeasure> used = [.. measures];
        while (true)
        {
            CdCombinedMeasure mean = Mean(used);
            if (used.Count == 1) return mean;
            // The measure furthest from the others, against its own uncertainty.
            CdPhotoMeasure? worst = null;
            double worstShare = 0;
            foreach (CdPhotoMeasure m in used)
            {
                double apart = CdPhotoAnalyzer.TwistBetween(m.InnerRadiusMm, m.OuterRadiusMm, mean.InnerRadiusMm, mean.OuterRadiusMm, sectors);
                double allowed = Math.Max(AlwaysAgreeDegrees, DisagreeShare * Uncertainty(m));
                if (apart > allowed && apart / allowed > worstShare) (worst, worstShare) = (m, apart / allowed);
            }
            if (worst is null) return mean;
            used.Remove(worst.Value);
        }
    }

    private static double Uncertainty(CdPhotoMeasure m) =>
        double.IsFinite(m.UncertaintyDegrees) ? Math.Max(MinUncertaintyDegrees, m.UncertaintyDegrees) : 1e6;

    private static CdCombinedMeasure Mean(List<CdPhotoMeasure> measures)
    {
        if (measures.Count == 1)
            return new CdCombinedMeasure(measures[0].InnerRadiusMm, measures[0].OuterRadiusMm, Uncertainty(measures[0]), 1);
        double w = 0, r0 = 0, r1 = 0;
        foreach (CdPhotoMeasure m in measures)
        {
            double u = Uncertainty(m), weight = 1 / (u * u);
            w += weight;
            r0 += weight * m.InnerRadiusMm;
            r1 += weight * m.OuterRadiusMm;
        }
        return new CdCombinedMeasure(r0 / w, r1 / w, 1 / Math.Sqrt(w), measures.Count);
    }
}
