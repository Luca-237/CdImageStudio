using System.Globalization;
using System.IO;
using DiscImageStudio.Cd;

/// <summary>How a synthetic phone photo of a calibration disc is taken.</summary>
internal sealed record PhotoConditions(
    int Seed,
    int Size = 2200,
    double DiscFraction = 0.92,
    double Contrast = 0.05,
    double Noise = 0.02,
    double Glare = 0.15,
    double TiltDegrees = 6,
    bool Mirror = false,
    bool LighterBurn = false,
    double RimClickPixels = 2.5,
    int RimPoints = 8,
    double BlurPixels = 1.0,
    double DistanceMm = 150);

/// <summary>
/// Renders what a phone sees: the plan's bytes laid on a disc whose real track is (t0, t1), seen through a
/// slightly tilted pinhole camera, with reflections, blur and noise. Every pixel averages 2x2 points; each
/// point takes the byte of the track that passes there.
/// </summary>
internal static class SyntheticPhoto
{
    public static (CdPhotoImage Photo, List<CdPhotoPoint> Rim) Take(ICdCalibrationDisc plan, double t0, double t1,
        PhotoConditions c)
    {
        Random random = new(c.Seed);
        int size = c.Size;
        double focal = c.DiscFraction * size / 2 / CdPhotoAnalyzer.DiscRadiusMm * c.DistanceMm;
        double distance = c.DistanceMm, tilt = c.TiltDegrees * Math.PI / 180, spin = random.NextDouble() * 2 * Math.PI;
        double trackStart = random.NextDouble() * 2 * Math.PI;
        double cx = size / 2.0 + random.Next(-20, 21), cy = size / 2.0 + random.Next(-20, 21);
        // A pixel's own point is its centre (the renderer samples x + 0.25 and x + 0.75); the program counts pixels
        // from their centres.
        CdPhotoAnalyzer.TraceTruthCentre = (cx - 0.5, cy - 0.5);
        double length = CdSpiralPlan.TrackLengthMm(plan.Record.Sectors);
        double range = (t1 * t1) - (t0 * t0);
        long geometryBytes = plan.Nominal.GeometryBytes, totalBytes = plan.Nominal.TotalBytes;
        double glareX = size * (0.25 + 0.5 * random.NextDouble()), glareY = size * (0.25 + 0.5 * random.NextDouble());
        double streak = random.NextDouble() * Math.PI;

        (double X, double Y) Forward(double u, double v)
        {
            if (c.Mirror) u = -u;
            double ru = (u * Math.Cos(spin)) - (v * Math.Sin(spin)), rv = (u * Math.Sin(spin)) + (v * Math.Cos(spin));
            double z = distance + (rv * Math.Sin(tilt));
            return (cx + (focal * ru / z), cy + (focal * rv * Math.Cos(tilt) / z));
        }

        (double U, double V) Inverse(double x, double y)
        {
            double X = (x - cx) / focal, Y = (y - cy) / focal;
            double rv = Y * distance / (Math.Cos(tilt) - (Y * Math.Sin(tilt)));
            double ru = X * (distance + (rv * Math.Sin(tilt)));
            double u = (ru * Math.Cos(spin)) + (rv * Math.Sin(spin)), v = (-ru * Math.Sin(spin)) + (rv * Math.Cos(spin));
            return (c.Mirror ? -u : u, v);
        }

        double Reflectance(double u, double v)
        {
            double r = Math.Sqrt((u * u) + (v * v));
            if (r > CdPhotoAnalyzer.DiscRadiusMm) return 0.18;
            if (r < 7.5) return 0.08;
            if (r < 22) return 0.45;
            double progress = ((r * r) - (t0 * t0)) / range;
            double theta = Math.Atan2(v, u);
            double trackAngle = trackStart + (2.0 * length * (r - t0) / range);
            double delta = Math.IEEERemainder(theta - trackAngle, 2 * Math.PI);
            progress += delta * r / length;
            long position = (long)(progress * geometryBytes);
            if (position < 0 || position >= totalBytes) return 0.6;
            double darkness = 1.0 - (plan.SampleGray(position) / 255.0);
            return 0.58 + ((c.LighterBurn ? 1 : -1) * c.Contrast * darkness);
        }

        float[] gray = new float[size * size];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                double sum = 0;
                for (int sy = 0; sy < 2; sy++)
                    for (int sx = 0; sx < 2; sx++)
                    {
                        (double u, double v) = Inverse(x + 0.25 + (0.5 * sx), y + 0.25 + (0.5 * sy));
                        sum += Reflectance(u, v);
                    }
                double value = sum / 4;
                double gx = x - glareX, gy = y - glareY;
                value += c.Glare * Math.Exp(-((gx * gx) + (gy * gy)) / (2 * Math.Pow(0.18 * size, 2)));
                double across = ((x - cx) * Math.Sin(streak)) - ((y - cy) * Math.Cos(streak));
                value += 0.6 * c.Glare * Math.Exp(-(across * across) / (2 * Math.Pow(0.03 * size, 2)));
                gray[(y * size) + x] = (float)value;
            }
        });

        float[] blurred = Blur(gray, size, c.BlurPixels);
        Random noise = new(c.Seed * 31 + 7);
        for (int i = 0; i < blurred.Length; i++)
        {
            double g = Math.Sqrt(-2 * Math.Log(1 - noise.NextDouble())) * Math.Cos(2 * Math.PI * noise.NextDouble());
            blurred[i] = (float)Math.Clamp(blurred[i] + (c.Noise * g), 0, 1);
        }

        List<CdPhotoPoint> rim = [];
        double first = random.NextDouble() * 2 * Math.PI;
        for (int i = 0; i < c.RimPoints; i++)
        {
            double a = first + (2 * Math.PI * i / c.RimPoints) + ((random.NextDouble() - 0.5) * 0.3);
            (double x, double y) = Forward(CdPhotoAnalyzer.DiscRadiusMm * Math.Cos(a), CdPhotoAnalyzer.DiscRadiusMm * Math.Sin(a));
            rim.Add(new CdPhotoPoint(x + ((random.NextDouble() - 0.5) * 2 * c.RimClickPixels),
                y + ((random.NextDouble() - 0.5) * 2 * c.RimClickPixels)));
        }
        return (new CdPhotoImage(size, size, blurred), rim);
    }

    private static float[] Blur(float[] source, int size, double sigma)
    {
        if (sigma <= 0) return source;
        int radius = (int)Math.Ceiling(2.5 * sigma);
        double[] kernel = new double[(2 * radius) + 1];
        for (int i = -radius; i <= radius; i++) kernel[i + radius] = Math.Exp(-(i * i) / (2 * sigma * sigma));
        double total = kernel.Sum();
        for (int i = 0; i < kernel.Length; i++) kernel[i] /= total;
        float[] temp = new float[source.Length], result = new float[source.Length];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                double s = 0;
                for (int k = -radius; k <= radius; k++) s += kernel[k + radius] * source[(y * size) + Math.Clamp(x + k, 0, size - 1)];
                temp[(y * size) + x] = (float)s;
            }
        });
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                double s = 0;
                for (int k = -radius; k <= radius; k++) s += kernel[k + radius] * temp[(Math.Clamp(y + k, 0, size - 1) * size) + x];
                result[(y * size) + x] = (float)s;
            }
        });
        return result;
    }

    /// <summary>
    /// The same photo in colour, with what a real CD-R throws back under a ceiling lamp: the dye's own tint, a
    /// rainbow fan (colours that change with the radius, in a sector of the disc) and a lamp burnt out to white.
    /// The colours go through the same conversion as a loaded photo.
    /// </summary>
    public static CdPhotoImage WithRainbow(CdPhotoImage photo, int seed, double strength = 0.35)
    {
        Random random = new(seed * 17 + 3);
        int w = photo.Width, h = photo.Height;
        double cx = w / 2.0, cy = h / 2.0, size = Math.Min(w, h);
        double fan = random.NextDouble() * 2 * Math.PI, fanWidth = 0.45;
        double lampX = w * (0.3 + 0.4 * random.NextDouble()), lampY = h * (0.3 + 0.4 * random.NextDouble());
        byte[] bgra = new byte[w * h * 4];
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                double g = photo.Gray[(y * w) + x];
                // Dye tint: a little green-blue.
                double r = g * 0.93, gg = g * 1.02, b = g * 1.06;
                double dx = x - cx, dy = y - cy, radius = Math.Sqrt((dx * dx) + (dy * dy)) / size;
                double angle = Math.Atan2(dy, dx);
                double off = Math.IEEERemainder(angle - fan, 2 * Math.PI);
                if (radius > 0.12 && radius < 0.47)
                {
                    double weight = strength * Math.Exp(-(off * off) / (2 * fanWidth * fanWidth / 4));
                    double hue = (radius * 9) + (off * 2);
                    r += weight * (0.5 + 0.5 * Math.Cos(2 * Math.PI * hue));
                    gg += weight * (0.5 + 0.5 * Math.Cos(2 * Math.PI * (hue - 1.0 / 3)));
                    b += weight * (0.5 + 0.5 * Math.Cos(2 * Math.PI * (hue - 2.0 / 3)));
                }
                double lx = x - lampX, ly = y - lampY;
                double lamp = 1.6 * Math.Exp(-((lx * lx) + (ly * ly)) / (2 * Math.Pow(0.025 * size, 2)));
                r += lamp; gg += lamp; b += lamp;
                int p = ((y * w) + x) * 4;
                bgra[p] = (byte)Math.Clamp(b * 255, 0, 255);
                bgra[p + 1] = (byte)Math.Clamp(gg * 255, 0, 255);
                bgra[p + 2] = (byte)Math.Clamp(r * 255, 0, 255);
                bgra[p + 3] = 255;
            }
        });
        return CdPhotoImage.FromBgra(w, h, bgra, w * 4);
    }

    /// <summary>Saves the photo as an 8-bit PGM, for looking at it while developing.</summary>
    public static void SavePgm(CdPhotoImage photo, string path)
    {
        using FileStream file = File.Create(path);
        byte[] header = System.Text.Encoding.ASCII.GetBytes($"P5\n{photo.Width} {photo.Height}\n255\n");
        file.Write(header);
        byte[] pixels = photo.Gray.Select(v => (byte)Math.Clamp(v * 255, 0, 255)).ToArray();
        file.Write(pixels);
    }
}

internal static class CdPhotoCalibrationTests
{
    private const long Sectors = 359_849;

    public static void Run()
    {
        if (GitHubAnnotations.Enabled)
            CdPhotoAnalyzer.Trace = line =>
            {
                if (!line.StartsWith("rate r=", StringComparison.Ordinal)) lock (Traces) Traces.Add(line);
            };
        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_TRACE") is not null)
            CdPhotoAnalyzer.Trace = line => { if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_RATES") is not null || !line.StartsWith("rate r=", StringComparison.Ordinal)) Console.WriteLine("   " + line); };
        string only = Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_ONLY") ?? "search fine chain rainbow rim batches";
        if (only.Contains("search")) SearchFindsTheBatch();
        if (only.Contains("fine")) FineStraightensTheDrawing();
        if (only.Contains("chain")) ChainFromNothing();
        if (only.Contains("rainbow")) RainbowIsLeftOut();
        if (only.Contains("rim")) RimIsFoundAlone();
        if (only.Contains("batches")) WholeBatches();
        if (only.Contains("precision")) Precision();
        GitHubAnnotations.Notice("Fotos simuladas:\n" + string.Join("\n", Reports));
        GitHubAnnotations.Notice("Detalle de seed 1 y 11:\n" + string.Join("\n", Detail));
        if (Failures.Count > 0)
        {
            string summary = $"{Failures.Count} casos fallaron:\n" + string.Join("\n", Failures);
            GitHubAnnotations.Error(summary);
            throw new InvalidOperationException(summary);
        }
        Console.WriteLine("CD photo calibration tests passed.");
    }

    /// <summary>Round 1 over the whole range of 80 minute CD-R, with faint burns, reflections and mirrored photos.</summary>
    private static void SearchFindsTheBatch()
    {
        CdRulerRecord search = new(CdSpiralPlan.SearchRound, 25.05, 58.05, Sectors, Sectors - 2);
        CdSpiralPlan plan = new(search);
        (double, double, PhotoConditions)[] cases =
        [
            (24.92, 57.84, new PhotoConditions(1)),
            (25.28, 58.28, new PhotoConditions(2, Mirror: true)),
            (24.60, 57.45, new PhotoConditions(3, Contrast: 0.03, Glare: 0.25)),
            (25.55, 58.60, new PhotoConditions(4, LighterBurn: true, TiltDegrees: 10)),
            (24.84, 58.02, new PhotoConditions(5, Size: 1700, RimPoints: 5, RimClickPixels: 4)),
        ];
        foreach ((double t0, double t1, PhotoConditions conditions) in cases)
        {
            (CdPhotoImage photo, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, conditions);
            SaveForLooking(photo, $"search-{conditions.Seed}");
            CdPhotoAnalyzer.TraceTruth = (t0, t1);
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, AutoRim(photo, rim));
            double left = CdPhotoAnalyzer.TwistBetween(result.InnerRadiusMm, result.OuterRadiusMm, t0, t1, Sectors);
            Report("search", t0, t1, conditions, result, left);
            Require(result.Success, $"search {conditions.Seed}: {result.Message}");
            Require(result.Mirrored == conditions.Mirror, $"search {conditions.Seed}: mirror not detected");
            // The next disc (fine) has to see a slow swirl: under about 20 micrometres everywhere.
            Require(Math.Abs(result.InnerRadiusMm - t0) < 0.02 && Math.Abs(result.OuterRadiusMm - t1) < 0.02,
                $"search {conditions.Seed}: {result.InnerRadiusMm:F4}/{result.OuterRadiusMm:F4} vs {t0}/{t1}");
        }
    }

    /// <summary>A fine disc drawn a few micrometres off: the photo has to bring the twist under a few degrees.</summary>
    private static void FineStraightensTheDrawing()
    {
        (double, double, double, double, PhotoConditions)[] cases =
        [
            (24.9216, 57.8389, 0.004, -0.006, new PhotoConditions(11)),
            (25.2767, 58.2833, -0.010, 0.008, new PhotoConditions(12, Mirror: true, Contrast: 0.03)),
            (24.8378, 58.0209, 0.002, 0.003, new PhotoConditions(13, Glare: 0.3, LighterBurn: true)),
            (25.1394, 58.0972, 0.015, 0.012, new PhotoConditions(14, TiltDegrees: 12, RimPoints: 5)),
            (25.1394, 58.0972, 0.015, 0.012, new PhotoConditions(14, TiltDegrees: 12, RimPoints: 60, RimClickPixels: 0.3)),
            (25.1394, 58.0972, 0.015, 0.012, new PhotoConditions(14, TiltDegrees: 3, RimPoints: 5)),
            // As far off as a search disc can leave it.
            (24.9300, 57.8100, -0.030, 0.040, new PhotoConditions(15)),
            (25.4100, 58.3500, 0.035, -0.035, new PhotoConditions(16, Contrast: 0.035, Mirror: true)),
        ];
        foreach ((double t0, double t1, double e0, double e1, PhotoConditions conditions) in cases)
        {
            CdSpiralPlan plan = new(new CdRulerRecord(CdSpiralPlan.FineRound, t0 + e0, t1 + e1, Sectors, Sectors - 2));
            (CdPhotoImage photo, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, conditions);
            CdPhotoAnalyzer.TraceTruth = (t0, t1);
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, AutoRim(photo, rim));
            double left = CdPhotoAnalyzer.TwistBetween(result.InnerRadiusMm, result.OuterRadiusMm, t0, t1, Sectors);
            Report("fine", t0, t1, conditions, result, left);
            Require(result.Success && result.PreciseFit, $"fine {conditions.Seed}: {result.Message}");
            // About a micrometre of the track radii: no visible twist over a drawing (the ring discs left 2 to 19).
            Require(left < 15.0, $"fine {conditions.Seed}: twist left {left:F1} degrees");
        }
    }

    /// <summary>The whole wizard path for an unknown batch: one search disc, then fine discs until it is straight.</summary>
    private static void ChainFromNothing()
    {
        (double t0, double t1) = (25.18, 57.66);
        CdRulerRecord record = new(CdSpiralPlan.SearchRound, 25.05, 58.05, Sectors, Sectors - 2);
        for (int disc = 1; disc <= 3; disc++)
        {
            CdSpiralPlan plan = new(record);
            PhotoConditions conditions = new(100 + disc, Contrast: 0.035);
            (CdPhotoImage photo, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, conditions);
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, AutoRim(photo, rim));
            double left = CdPhotoAnalyzer.TwistBetween(result.InnerRadiusMm, result.OuterRadiusMm, t0, t1, Sectors);
            Report($"chain {disc}", t0, t1, conditions, result, left);
            Require(result.Success, $"chain disc {disc}: {result.Message}");
            record = record with { Round = CdSpiralPlan.FineRound + disc - 1, InnerRadiusMm = result.InnerRadiusMm,
                OuterRadiusMm = result.OuterRadiusMm };
            if (disc >= 2) Require(left < 15.0, $"chain disc {disc}: twist left {left:F1} degrees");
        }
    }

    /// <summary>
    /// Fine discs photographed in colour with a rainbow fan and a lamp: with the colourful and white pixels left
    /// out the measure stays precise.
    /// </summary>
    private static void RainbowIsLeftOut()
    {
        (double, double, double, double, PhotoConditions)[] cases =
        [
            (24.9216, 57.8389, 0.004, -0.006, new PhotoConditions(21, Glare: 0.05)),
            (25.2767, 58.2833, -0.010, 0.008, new PhotoConditions(22, Glare: 0.05, Mirror: true)),
            (24.8378, 58.0209, 0.002, 0.003, new PhotoConditions(23, Glare: 0.05, TiltDegrees: 9)),
        ];
        foreach ((double t0, double t1, double e0, double e1, PhotoConditions conditions) in cases)
        {
            CdSpiralPlan plan = new(new CdRulerRecord(CdSpiralPlan.FineRound, t0 + e0, t1 + e1, Sectors, Sectors - 2));
            (CdPhotoImage gray, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, conditions);
            CdPhotoImage photo = SyntheticPhoto.WithRainbow(gray, conditions.Seed);
            CdPhotoAnalyzer.TraceTruth = (t0, t1);
            if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_VERBOSE") is not null)
            {
                CdPhotoResult unmasked = CdPhotoAnalyzer.Analyze(plan, photo.WithoutMask(), rim);
                double unmaskedLeft = CdPhotoAnalyzer.TwistBetween(unmasked.InnerRadiusMm, unmasked.OuterRadiusMm, t0, t1, Sectors);
                Report("no mask", t0, t1, conditions, unmasked, unmaskedLeft);
            }
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, AutoRim(photo, rim));
            double left = CdPhotoAnalyzer.TwistBetween(result.InnerRadiusMm, result.OuterRadiusMm, t0, t1, Sectors);
            Report(string.Create(CultureInfo.InvariantCulture, $"rainbow {photo.UnreliableFraction:P0}"), t0, t1, conditions, result, left);
            Require(result.Success && result.PreciseFit, $"rainbow {conditions.Seed}: {result.Message}");
            Require(left < 30.0, $"rainbow {conditions.Seed}: twist left {left:F1} degrees");
        }
    }

    /// <summary>
    /// The whole story of a batch, as the wizard runs it: an unknown CD-R batch (track radii anywhere in the
    /// 80 minute range), a search disc, fine discs until the photo says the drawing came out straight, each photo
    /// taken differently (tilt, mirror, faint or lighter burn, glare, a rainbow in colour, the edge found alone or
    /// marked by hand). A photo that cannot be measured is taken again, as the user would. At the end the final
    /// disc is laid out with the calibrated geometry through <see cref="CdDiscParameters"/>, the same code that
    /// draws the user's picture, and compared with where every byte really lands on the batch's track.
    /// </summary>
    private static void WholeBatches()
    {
        int count = int.TryParse(Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_BATCHES"), out int n) ? n : 8;
        int first = int.TryParse(Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_FIRST_BATCH"), out int f) ? f : 1;
        for (int batch = first; batch < first + count; batch++)
        {
            Random random = new(batch * 7919);
            double t0 = 24.6 + (0.9 * random.NextDouble()), t1 = 57.45 + (1.1 * random.NextDouble());
            // Most batches start from nothing; some from a sibling mould of a calibrated factory (a fine disc first).
            bool fromSibling = batch % 4 == 0;
            CdRulerRecord record = fromSibling
                ? new(CdSpiralPlan.FineRound, t0 + ((random.NextDouble() - 0.5) * 0.04), t1 + ((random.NextDouble() - 0.5) * 0.04), Sectors, Sectors - 2)
                : new(CdSpiralPlan.SearchRound, 25.05, 58.05, Sectors, Sectors - 2);
            List<string> steps = [];
            List<(int Round, CdPhotoMeasure Measure)> earlier = [];
            int discs = 0, photos = 0;
            bool done = false;
            string? failure = null;
            while (!done && failure is null)
            {
                discs++;
                CdSpiralPlan plan;
                try
                {
                    plan = new CdSpiralPlan(record);
                }
                catch (ArgumentException exception)
                {
                    failure = "disc " + discs + " cannot be drawn: " + exception.Message;
                    break;
                }
                // The wizard's own decision (CdCalibrationLibrary.ApplyPhoto): the precise fine photos of the batch
                // are combined; a nearly straight disc finishes, or asks for another photo while they are unsure.
                CdPhotoDecision decision = default;
                while (failure is null)
                {
                    CdPhotoResult? result = null;
                    for (int attempt = 0; attempt < 3 && result is not { Success: true }; attempt++)
                    {
                        photos++;
                        (CdPhotoImage photo, List<CdPhotoPoint> rim, string how) = RandomPhoto(plan, t0, t1, random, (batch * 100) + photos);
                        CdPhotoAnalyzer.TraceTruth = (t0, t1);
                        Action<string>? trace = CdPhotoAnalyzer.Trace;
                        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_TRACE_SEED") == ((batch * 100) + photos).ToString(CultureInfo.InvariantCulture))
                            CdPhotoAnalyzer.Trace = line => Console.WriteLine("   " + line);
                        result = CdPhotoAnalyzer.AnalyzeBest(plan, photo, AutoRim(photo, rim));
                        CdPhotoAnalyzer.Trace = trace;
                        double left = CdPhotoAnalyzer.TwistBetween(result.InnerRadiusMm, result.OuterRadiusMm, t0, t1, Sectors);
                        steps.Add(string.Create(CultureInfo.InvariantCulture,
                            $"  disc {discs} ({(plan.IsSearch ? "search" : "fine")}) photo {how}: {(result.Success ? "" : "FAILED ")}"
                            + $"err {1000 * (result.InnerRadiusMm - t0):F1}/{1000 * (result.OuterRadiusMm - t1):F1} um, seen {result.MeasuredTwistDegrees:F0} deg, "
                            + $"left {left:F1} deg, unc {result.UncertaintyDegrees:F0}, precise={result.PreciseFit} {(result.Success ? "" : result.Message)}"));
                    }
                    if (result is not { Success: true })
                    {
                        failure = $"disc {discs}: three photos could not be measured";
                        break;
                    }
                    decision = CdPhotoCombination.Decide(record, result, earlier);
                    if (!plan.IsSearch && result.PreciseFit)
                        earlier.Add((record.Round, new CdPhotoMeasure(result.InnerRadiusMm, result.OuterRadiusMm, result.UncertaintyDegrees)));
                    if (decision.PhotosCombined > 1 || decision.Step == CdPhotoStep.AnotherPhoto)
                        steps.Add(string.Create(CultureInfo.InvariantCulture,
                            $"    {decision.Step}: {decision.PhotosCombined} photos combined, unc {decision.UncertaintyDegrees:F0}, left "
                            + $"{CdPhotoAnalyzer.TwistBetween(decision.InnerRadiusMm, decision.OuterRadiusMm, t0, t1, Sectors):F1} deg"));
                    if (decision.Step != CdPhotoStep.AnotherPhoto) break;
                }
                if (failure is not null) break;
                done = decision.Step == CdPhotoStep.Done;
                int nextRound = decision.Step == CdPhotoStep.NextDisc ? record.Round + 1 : record.Round;
                if (decision.Step == CdPhotoStep.NextDisc && nextRound - CdSpiralPlan.FineRound >= 4)
                    failure = "four fine discs without settling";
                record = record with
                {
                    Round = nextRound,
                    InnerRadiusMm = decision.InnerRadiusMm,
                    OuterRadiusMm = decision.OuterRadiusMm,
                };
            }

            string summary;
            if (failure is null)
            {
                (double twist, double radial) = FinalDisc(record.InnerRadiusMm, record.OuterRadiusMm, t0, t1);
                summary = string.Create(CultureInfo.InvariantCulture,
                    $"batch {batch,2} ({t0:F3}/{t1:F3}{(fromSibling ? ", sibling" : "")}): {discs} discs, {photos} photos, final drawing twisted {twist:F1} deg, radius off {1000 * radial:F1} um");
                Require(twist <= 10, $"batch {batch}: the final drawing is twisted {twist:F1} degrees");
                Require(radial <= 0.02, $"batch {batch}: the final drawing is {1000 * radial:F1} um off in radius");
                Require(discs <= 4, $"batch {batch}: {discs} test discs");
            }
            else
            {
                summary = $"batch {batch,2}: NOT CALIBRATED ({failure})";
                Require(false, $"batch {batch}: {failure}");
            }
            Reports.Add(summary);
            Reports.AddRange(steps);
            if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_VERBOSE") is not null)
            {
                Console.WriteLine(summary);
                foreach (string step in steps) Console.WriteLine(step);
            }
        }
    }

    /// <summary>
    /// Development aid (not in the default run): many photos of one fine disc, taken different ways, to see which
    /// conditions move the measure. CDSTUDIO_PHOTO_VARY picks one condition to vary from a plain photo.
    /// </summary>
    private static void Precision()
    {
        (double t0, double t1) = (24.973, 57.971);
        CdSpiralPlan plan = new(new CdRulerRecord(CdSpiralPlan.FineRound + 1, t0 + 0.0008, t1 - 0.0004, Sectors, Sectors - 2));
        string vary = Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_VARY") ?? "random";
        string? one = Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_SEED");
        int first = one is null ? 900 : int.Parse(one, CultureInfo.InvariantCulture);
        int count = one is null ? int.Parse(Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_COUNT") ?? "10", CultureInfo.InvariantCulture) : 1;
        for (int k = 0; k < count; k++)
        {
            int seed = first + k;
            CdPhotoImage photo;
            List<CdPhotoPoint> rim;
            string how;
            if (vary == "random")
                (photo, rim, how) = RandomPhoto(plan, t0, t1, new Random(seed), seed);
            else
            {
                PhotoConditions c = vary switch
                {
                    "plain" => new(seed, TiltDegrees: 0, Glare: 0.05),
                    "size" => new(seed, Size: 1700 + (100 * k), TiltDegrees: 0, Glare: 0.05),
                    "tilt" => new(seed, TiltDegrees: 1.2 * k, Glare: 0.05),
                    "glare" => new(seed, TiltDegrees: 0, Glare: 0.03 * k),
                    "contrast" => new(seed, TiltDegrees: 0, Glare: 0.05, Contrast: 0.03 + (0.005 * k)),
                    "distance" => new(seed, TiltDegrees: 6, Glare: 0.05, DistanceMm: 150 + (20 * k)),
                    _ => new(seed),
                };
                (photo, rim) = SyntheticPhoto.Take(plan, t0, t1, c);
                how = string.Create(CultureInfo.InvariantCulture, $"{vary} #{k} size {c.Size} tilt {c.TiltDegrees:F1} glare {c.Glare:F2} contrast {c.Contrast:F3} dist {c.DistanceMm}");
            }
            CdPhotoAnalyzer.TraceTruth = (t0, t1);
            if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_NOMASK") is not null) photo = photo.WithoutMask();
            else Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"   masked {100 * photo.UnreliableFraction:F1} %"));
            CdPhotoResult r = CdPhotoAnalyzer.AnalyzeBest(plan, photo, AutoRim(photo, rim));
            double left = CdPhotoAnalyzer.TwistBetween(r.InnerRadiusMm, r.OuterRadiusMm, t0, t1, Sectors);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{how}: err {1000 * (r.InnerRadiusMm - t0):F2}/{1000 * (r.OuterRadiusMm - t1):F2} um sum {1000 * (r.InnerRadiusMm - t0 + r.OuterRadiusMm - t1):F2} left {left:F1} rms {r.ResidualRms:F2} unc {r.UncertaintyDegrees:F1} precise={r.PreciseFit}"));
        }
    }

    /// <summary>One phone photo of a test disc, taken some random way, and how it was taken.</summary>
    private static (CdPhotoImage Photo, List<CdPhotoPoint> Rim, string How) RandomPhoto(CdSpiralPlan plan, double t0, double t1,
        Random random, int seed)
    {
        PhotoConditions conditions = new(seed,
            Size: 1700 + random.Next(900),
            DiscFraction: 0.78 + (0.16 * random.NextDouble()),
            Contrast: 0.03 + (0.05 * random.NextDouble()),
            Noise: 0.01 + (0.02 * random.NextDouble()),
            Glare: 0.05 + (0.25 * random.NextDouble()),
            TiltDegrees: 12 * random.NextDouble(),
            Mirror: random.NextDouble() < 0.2,
            LighterBurn: random.NextDouble() < 0.2,
            RimClickPixels: 1 + (3 * random.NextDouble()),
            RimPoints: 6 + random.Next(5),
            BlurPixels: 0.8 + (0.8 * random.NextDouble()),
            DistanceMm: 150 + (150 * random.NextDouble()));
        bool rainbow = random.NextDouble() < 0.5;
        double strength = 0.2 + (0.25 * random.NextDouble());
        (CdPhotoImage photo, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, conditions);
        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_NO_RAINBOW") is not null) rainbow = false;
        if (rainbow) photo = SyntheticPhoto.WithRainbow(photo, seed, strength);
        SaveForLooking(photo, $"batch-photo-{seed}");
        string how = string.Create(CultureInfo.InvariantCulture,
            $"#{seed} {conditions.Size}px fill {conditions.DiscFraction:F2} tilt {conditions.TiltDegrees:F0} contrast {conditions.Contrast:F3} noise {conditions.Noise:F3} blur {conditions.BlurPixels:F1} glare {conditions.Glare:F2}"
            + $"{(conditions.Mirror ? " mirror" : "")}{(conditions.LighterBurn ? " lighter" : "")}{(rainbow ? " rainbow" : "")}");
        return (photo, rim, how);
    }

    /// <summary>
    /// The final disc: every byte is drawn where the calibrated geometry says (the picture is sampled there) and
    /// lands where the batch's real track puts it. Returns how much a straight line from 26 to 57.5 mm turns
    /// (degrees) and how far the picture moves in radius (mm), over the drawn ring.
    /// </summary>
    private static (double TwistDegrees, double RadialMm) FinalDisc(double r0, double r1, double t0, double t1)
    {
        CdDiscParameters drawn = new(r0, r1, Sectors, UsableSectors: Sectors - 2);
        CdDiscParameters real = new(t0, t1, Sectors, UsableSectors: Sectors - 2);
        double minTurn = double.MaxValue, maxTurn = double.MinValue, radial = 0;
        for (int i = 0; i <= 2000; i++)
        {
            long position = (long)(drawn.GeometryBytes * (i / 2000.0));
            (double rd, double ad) = drawn.PolarFromByte(position);
            (double rt, double at) = real.PolarFromByte(position);
            if (rt < 26 || rt > 57.5) continue;
            double turn = at - ad;
            minTurn = Math.Min(minTurn, turn);
            maxTurn = Math.Max(maxTurn, turn);
            radial = Math.Max(radial, Math.Abs(rt - rd));
        }
        return ((maxTurn - minTurn) * 180 / Math.PI, radial);
    }

    /// <summary>The disc edge found alone lands where the disc really is, within a fraction of a pixel.</summary>
    private static void RimIsFoundAlone()
    {
        CdSpiralPlan plan = new(new CdRulerRecord(CdSpiralPlan.FineRound, 24.93, 57.83, Sectors, Sectors - 2));
        PhotoConditions[] cases =
        [
            new(31), new(32, TiltDegrees: 12, Mirror: true), new(33, Glare: 0.35, Contrast: 0.03), new(34, Size: 1400, DiscFraction: 0.8),
        ];
        foreach (PhotoConditions conditions in cases)
        {
            // The marked points, taken with no click error and many of them, are the true edge.
            (CdPhotoImage photo, List<CdPhotoPoint> truth) = SyntheticPhoto.Take(plan, 24.93, 57.83,
                conditions with { RimPoints = 72, RimClickPixels = 0 });
            CdRimDetection found = CdPhotoAnalyzer.DetectRim(photo);
            IReadOnlyList<CdPhotoPoint> outline = found.Points.Count >= 5 ? CdPhotoAnalyzer.RimOutline(found.Points, count: 6000) : [];
            double worst = outline.Count == 0 ? double.PositiveInfinity
                : truth.Max(t => outline.Min(o => Math.Sqrt(((o.X - t.X) * (o.X - t.X)) + ((o.Y - t.Y) * (o.Y - t.Y)))));
            string line = string.Create(CultureInfo.InvariantCulture,
                $"rim      seed {conditions.Seed,3}: found={found.Found} coverage={found.Coverage:F2} rms={found.RmsPixels:F2}px worst miss {worst:F2}px");
            Reports.Add(line);
            if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_VERBOSE") is not null) Console.WriteLine(line);
            Require(found.Found, $"rim {conditions.Seed}: {found.Message}");
            Require(worst < 1.0, $"rim {conditions.Seed}: edge off by {worst:F2} px");
        }
    }

    /// <summary>
    /// The edge as the program uses it: found alone, or the points marked by hand when it is not found (or when
    /// CDSTUDIO_PHOTO_MARKED_RIM is set, to check the hand-marked path).
    /// </summary>
    private static IReadOnlyList<CdPhotoPoint> AutoRim(CdPhotoImage photo, List<CdPhotoPoint> marked)
    {
        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_MARKED_RIM") is not null) return marked;
        CdRimDetection found = CdPhotoAnalyzer.DetectRim(photo);
        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_VERBOSE") is not null)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"   rim auto: found={found.Found} points={found.Points.Count} coverage={found.Coverage:F2} rms={found.RmsPixels:F2}px"));
        return found.Found ? found.Points : marked;
    }

    /// <summary>Saves the photo as PGM in CDSTUDIO_PHOTO_SAVE, when set, to look at it while developing.</summary>
    private static void SaveForLooking(CdPhotoImage photo, string name)
    {
        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_SAVE") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            SyntheticPhoto.SavePgm(photo, Path.Combine(folder, name + ".pgm"));
            if (photo.Unreliable is { } mask)
                SyntheticPhoto.SavePgm(new CdPhotoImage(photo.Width, photo.Height, Array.ConvertAll(mask, m => m ? 1f : 0f)),
                    Path.Combine(folder, name + "-mask.pgm"));
        }
    }

    private static readonly List<string> Reports = [], Failures = [], Traces = [], Detail = [];

    private static void Report(string what, double t0, double t1, PhotoConditions c, CdPhotoResult r, double left)
    {
        string line = string.Create(CultureInfo.InvariantCulture,
            $"{what,-8} seed {c.Seed,3}: ok={r.Success} {r.InnerRadiusMm:F5}/{r.OuterRadiusMm:F5} (err {1000 * (r.InnerRadiusMm - t0):F2}/{1000 * (r.OuterRadiusMm - t1):F2} um) "
            + $"mirror={r.Mirrored} cov={r.InnerCoverage:F2}/{r.OuterCoverage:F2} rms={r.ResidualRms:F3} seen={r.MeasuredTwistDegrees:F0} "
            + $"left={left:F2} deg (+-{r.UncertaintyDegrees:F2}) precise={r.PreciseFit} {r.Message}");
        Reports.Add(line);
        lock (Traces)
        {
            if (c.Seed is 1 or 11) Detail.AddRange(Traces.Select(t => $"[{c.Seed}] {t}"));
            Traces.Clear();
        }
        if (Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_VERBOSE") is not null) Console.WriteLine(line);
    }

    private static void Require(bool condition, string message)
    {
        if (condition) return;
        // Every case runs; the misses are listed together at the end.
        Failures.Add(message);
        Console.WriteLine("   FALLA: " + message);
    }
}
