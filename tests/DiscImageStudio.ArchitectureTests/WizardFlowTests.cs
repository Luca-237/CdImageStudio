using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DiscImageStudio.Burning;
using DiscImageStudio.Cd;
using DiscImageStudio.Wizard;

/// <summary>
/// Drives the CD Studio wizard with a fake drive: batch detection from ATIP, three ruler rounds
/// read off a simulated "true" disc, then a data + image burn request. Must run on an STA thread.
/// </summary>
internal static class WizardFlowTests
{
    private const string TdkLeadIn = "97m15s17f";
    private const string RingCode = "CD-R 80 TDK-TEST 01";

    internal static void Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "cdstudio-wizard-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            GuideTexts();
            LibraryStarts(folder);
            WizardFlow(folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
        Console.WriteLine("CD Studio wizard tests passed.");
    }

    private static void GuideTexts()
    {
        string image = WizardBurnGuide.Text(WizardExportKind.ImageOnly, @"C:\x\MI_ALBUM.wav");
        string data = WizardBurnGuide.Text(WizardExportKind.DataAndImage, @"C:\x\MI_ALBUM.iso");
        Require(image.Contains("MI_ALBUM.cue") && !image.Contains(".iso"), "picture-only guide opens the CUE");
        Require(data.Contains("MI_ALBUM.iso") && data.Contains("DAO/SAO") && !data.Contains(".cue"), "data guide opens the ISO in DAO");
    }

    private static void LibraryStarts(string folder)
    {
        CdCalibrationLibrary library = new(Path.Combine(folder, "starts.json"));
        CdMediaIdentity tdk = new(TdkLeadIn, "79m59s74f", 359849, false, "AAAA-1111");
        CdCalibrationEntry unknown = library.FindOrStart(tdk);
        Require(unknown.Round == 1 && unknown.Status == CdCalibrationStatus.InProgress, "an unknown batch starts at round 1");
        CdCalibrationEntry cmc = library.FindOrStart(new("97m26s66f", "79m59s69f", 359844, false, "CWLHT-1744 DL14"));
        Require(cmc.Round == 3 && Math.Abs(cmc.InnerRadiusMm - 25.278) < 0.01, "a CMC batch starts at round 3 from its preset");
        bool rejected = false;
        try { library.FindOrStart(tdk with { RingCode = "" }); } catch (ArgumentException) { rejected = true; }
        Require(rejected, "a batch without ring code is not accepted");

        library.Save(unknown with { Status = CdCalibrationStatus.Done, Round = 4, InnerRadiusMm = 25.1, OuterRadiusMm = 58.0 });
        Require(library.FindOrStart(tdk with { RingCode = "aaaa 1111" }).Status == CdCalibrationStatus.Done,
            "the same ring code typed differently finds the calibrated batch");
        CdCalibrationEntry sibling = library.FindOrStart(tdk with { RingCode = "BBBB-2222" });
        Require(sibling is { Round: 3, Status: CdCalibrationStatus.InProgress, InnerRadiusMm: 25.1, OuterRadiusMm: 58.0 },
            "another mould with the same ATIP starts at round 3 from the calibrated one");
        Require(new CdMediaIdentity("97m26s66f", "x", 1, false).KnownFactory == "CMC Magnetics", "known factory is named");
    }

    private static void WizardFlow(string folder)
    {
        CdDiscParameters truth = new(25.0731, 57.9468, 359849);
        CdAtipInfo atip = new(TdkLeadIn, "79m59s74f", 359849, false);
        FakeBurner burner = new(atip);
        string libraryPath = Path.Combine(folder, "library.json");
        WizardViewModel wizard = new(new FakeProbe(atip), burner, new CdCalibrationLibrary(libraryPath), (_, _) => true);

        wizard.DetectDiscCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Require(wizard.NeedsRingCode && wizard.Calibration is null, "detection asks for the ring code: " + wizard.StatusText);
        Require(wizard.BatchText.Contains(TdkLeadIn), "the factory code is shown");
        wizard.RingCode = RingCode;
        wizard.ConfirmRingCodeCommand.Execute(null);
        Require(wizard.Calibration is { Round: 1 } && wizard.NeedsCalibration && !wizard.NeedsRingCode,
            "the ring code starts the batch calibration: " + wizard.StatusText);
        Require(!wizard.NextCommand.CanExecute(null), "an uncalibrated batch cannot continue");

        string exports = Path.Combine(folder, "exportado");
        Directory.CreateDirectory(exports);
        wizard.ExportCalibrationAsync(exports).GetAwaiter().GetResult();
        string wave = Path.Combine(exports, "calibracion-ronda1.wav");
        Require(File.Exists(wave) && new FileInfo(wave).Length > 359_000L * 2352, "the calibration disc is exported: " + wizard.StatusText);
        Require(File.ReadAllText(Path.ChangeExtension(wave, ".cue")).Contains("calibracion-ronda1.wav"), "the CUE points at the WAV");
        string guide = File.ReadAllText(Path.Combine(exports, WizardBurnGuide.FileName));
        Require(guide.Contains("calibracion-ronda1.cue") && guide.Contains("NO el .wav"), "the guide says to open the CUE");
        Directory.Delete(exports, recursive: true);

        for (int round = 1; round <= 4; round++)
        {
            wizard.BurnCalibrationDiscCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            OpticalBurnRequest request = burner.Last ?? throw new InvalidOperationException("no calibration burn");
            Require(request.MediaKind == OpticalBurnMediaKind.CdAudio && request.RequiredCdAtip == atip && request.EjectOnSuccess,
                $"round {round} burns a guarded CD audio ruler");
            Require(request.WriteSpeed?.SectorsPerSecond == 300, "the slowest write speed is chosen");

            if (round == CdLinePlan.LineRound)
            {
                Require(wizard.IsLineRound && wizard.InnerChoiceLabel.Contains("línea"), "round 4 asks for lines");
                CdLinePlan lines = new(wizard.Calibration!.RulerRecord);
                wizard.RingA = Straightest(lines, truth, CdLinePlan.InnerSet).ToString();
                wizard.RingB = Straightest(lines, truth, CdLinePlan.OuterSet).ToString();
            }
            else
            {
                CdRulerPlan plan = new(wizard.Calibration!.RulerRecord);
                CdRulerCell inner = Crispest(plan, truth, plan.Spec.InnerZone.Id), outer = Crispest(plan, truth, plan.Spec.OuterZone.Id);
                wizard.RingA = inner.Ring.ToString(); wizard.SectorA = inner.Sector.ToString();
                wizard.RingB = outer.Ring.ToString(); wizard.SectorB = outer.Sector.ToString();
            }
            wizard.ApplyCalibrationCommand.Execute(null);
            Require(round == 4 ? wizard.IsCalibrated : wizard.Calibration!.Round == round + 1, $"round {round} applied: " + wizard.StatusText);
        }
        Require(wizard.IsCalibrated, "four rounds calibrate the batch: " + wizard.StatusText);
        Require(Math.Abs(wizard.Calibration!.InnerRadiusMm - truth.InnerRadiusMm) < 0.0003
            && Math.Abs(wizard.Calibration.OuterRadiusMm - truth.OuterRadiusMm) < 0.0003, "calibration reaches the true radii");
        double twist = TwistSpreadDegrees(wizard.Calibration.DiscParameters, truth);
        Require(twist < 1.5, $"the calibrated picture is not twisted ({twist:F2} deg)");
        Require(new CdCalibrationLibrary(libraryPath).Find(new(TdkLeadIn, "79m59s74f", 359849, false, RingCode))?.Status
            == CdCalibrationStatus.Done, "the calibration is saved for the batch");
        Require(wizard.NextCommand.CanExecute(null), "a calibrated batch can continue");

        wizard.NextCommand.Execute(null);
        wizard.IsDataMode = true;
        wizard.NextCommand.Execute(null);
        Require(wizard.IsContentStep, "data mode shows the files step");
        string music = Path.Combine(folder, "musica");
        Directory.CreateDirectory(music);
        File.WriteAllBytes(Path.Combine(music, "01 tema.mp3"), new byte[40 * 1024 * 1024]);
        wizard.SetDataFolder(music);
        Require(wizard.CapacityFraction is > 0.03 and < 0.2, "40 MB of files take a small part of the disc: " + wizard.CapacityText);
        wizard.NextCommand.Execute(null);
        Require(wizard.IsDesignStep, "design step follows");

        string picture = Path.Combine(folder, "tapa.png");
        WriteTestPicture(picture);
        wizard.SetImage(picture);
        wizard.Scale = 1.2;
        Require(wizard.Preview is BitmapSource { PixelWidth: 520 }, "the preview is redrawn");
        wizard.NextCommand.Execute(null);
        Require(wizard.IsBurnStep && wizard.SummaryText.Contains("datos + imagen"), "the burn step shows the summary");

        burner.Last = null;
        wizard.BurnCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        OpticalBurnRequest final = burner.Last ?? throw new InvalidOperationException("no final burn: " + wizard.StatusText);
        Require(final.MediaKind == OpticalBurnMediaKind.CdData && final.ContentLength == 359847L * 2048,
            $"the final CD is a full Mode 1 data disc ({final.ContentLength})");
        Require(burner.ProducedBytes == final.ContentLength, $"the data + image stream is produced completely ({burner.ProducedBytes}): {wizard.StatusText}");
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

    private static CdRulerCell Crispest(CdRulerPlan plan, CdDiscParameters truth, string zone) =>
        plan.Cells.Where(c => c.Zone == zone).MaxBy(c => Coherence(plan, truth, c))!;

    private static double Coherence(CdRulerPlan plan, CdDiscParameters truth, CdRulerCell cell)
    {
        double radius = cell.LocalRadiusMm - cell.OffsetMm, r0 = plan.Nominal.InnerRadiusMm, r1 = plan.Nominal.OuterRadiusMm;
        long ByteAt(double r) => (long)((r * r - r0 * r0) / (r1 * r1 - r0 * r0) * plan.Nominal.GeometryBytes);
        long first = ByteAt(radius - 0.075), end = ByteAt(radius + 0.075);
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
            sum += Complex.FromPolarCoordinates(1, cell.Spokes
                * (cell.Hypothesis.PolarFromByte(position).ThetaRadians - truth.PolarFromByte(position).ThetaRadians));
            count++;
        }
        return count == 0 ? 0 : sum.Magnitude / count;
    }

    private static void WriteTestPicture(string path)
    {
        DrawingVisual visual = new();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.Black, null, new System.Windows.Rect(0, 0, 300, 200));
            context.DrawEllipse(Brushes.White, null, new System.Windows.Point(150, 100), 60, 60);
        }
        RenderTargetBitmap bitmap = new(300, 200, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(path);
        encoder.Save(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("WizardFlowTests: " + message);
    }

    private sealed class FakeProbe(CdAtipInfo atip) : IOpticalDriveProbe
    {
        public Task<OpticalDriveProbeResult> ProbeAsync(string? preferredDeviceId = null, CancellationToken cancellationToken = default)
        {
            OpticalDriveInfo drive = new("fake-drive", "HL-DT-ST", "DVDRAM GT80N", "1.00", ["E:\\"]);
            OpticalDriveMediaInfo media = new(0x09, "CD-R", OpticalDriveMediaFamily.Cd, OpticalDiscState.Blank, false, 0,
                null, null, atip, atip.LeadOutSectors, atip.LeadOutSectors - 2, atip.LeadOutSectors, 0, [], [1200, 600]);
            return Task.FromResult(new OpticalDriveProbeResult([drive], drive, media));
        }
    }

    private sealed class FakeBurner(CdAtipInfo atip) : IOpticalDiscBurner
    {
        public OpticalBurnRequest? Last { get; set; }
        public long ProducedBytes { get; private set; }

        public Task<IReadOnlyList<OpticalBurnDevice>> GetDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpticalBurnDevice>>([new("fake-drive", "Grabadora de prueba", ["E:\\"])]);

        public Task<long> GetMediaSectorCountAsync(string deviceId, OpticalBurnMediaKind mediaKind, CancellationToken cancellationToken = default) =>
            Task.FromResult(atip.LeadOutSectors);

        public Task<OpticalMediaCapacity> GetMediaCapacityAsync(string deviceId, OpticalBurnMediaKind mediaKind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpticalMediaCapacity(atip.LeadOutSectors, atip.LeadOutSectors - 2) { CdAtip = atip });

        public Task<IReadOnlyList<OpticalWriteSpeed>> GetSupportedWriteSpeedsAsync(string deviceId, OpticalBurnMediaKind mediaKind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpticalWriteSpeed>>([new(1200, false), new(300, false), new(600, false)]);

        public Task<OpticalBurnResult> BurnAsync(OpticalBurnRequest request, IProgress<OpticalBurnProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            request.Validate();
            Last = request;
            if (request.MediaKind == OpticalBurnMediaKind.CdData)
            {
                CountingStream counter = new();
                request.ProduceContent(counter, cancellationToken);
                ProducedBytes = counter.Length;
            }
            return Task.FromResult(new OpticalBurnResult(request.DeviceId, request.MediaKind, request.ContentLength, TimeSpan.FromSeconds(1)));
        }
    }

    private sealed class CountingStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;
    }
}
