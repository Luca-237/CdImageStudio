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
        string only = Environment.GetEnvironmentVariable("CDSTUDIO_PHOTO_ONLY") ?? "search fine chain";
        if (only.Contains("search")) SearchFindsTheBatch();
        if (only.Contains("fine")) FineStraightensTheDrawing();
        if (only.Contains("chain")) ChainFromNothing();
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
            CdPhotoAnalyzer.TraceTruth = (t0, t1);
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, rim);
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
            // As far off as a search disc can leave it.
            (24.9300, 57.8100, -0.030, 0.040, new PhotoConditions(15)),
            (25.4100, 58.3500, 0.035, -0.035, new PhotoConditions(16, Contrast: 0.035, Mirror: true)),
        ];
        foreach ((double t0, double t1, double e0, double e1, PhotoConditions conditions) in cases)
        {
            CdSpiralPlan plan = new(new CdRulerRecord(CdSpiralPlan.FineRound, t0 + e0, t1 + e1, Sectors, Sectors - 2));
            (CdPhotoImage photo, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, conditions);
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, rim);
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
            CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, photo, rim);
            double left = CdPhotoAnalyzer.TwistBetween(result.InnerRadiusMm, result.OuterRadiusMm, t0, t1, Sectors);
            Report($"chain {disc}", t0, t1, conditions, result, left);
            Require(result.Success, $"chain disc {disc}: {result.Message}");
            record = record with { Round = CdSpiralPlan.FineRound + disc - 1, InnerRadiusMm = result.InnerRadiusMm,
                OuterRadiusMm = result.OuterRadiusMm };
            if (disc >= 2) Require(left < 15.0, $"chain disc {disc}: twist left {left:F1} degrees");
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
