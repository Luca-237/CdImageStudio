using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DiscImageStudio.Burning;
using DiscImageStudio.Cd;
using DiscImageStudio.Wizard;

/// <summary>
/// Drives the CD Studio wizard with a fake drive: batch detection from ATIP and ring code, a search disc and
/// fine discs measured from synthetic phone photos of a simulated "true" disc, then a data + image burn
/// request. Also where each batch starts, taking a photo back, and that ring-disc calibrations of older
/// versions are calibrated again. Must run on an STA thread.
/// </summary>
internal static class WizardFlowTests
{
    private const string TdkLeadIn = "97m15s17f";
    private const string RingCode = "CDR80NE";

    internal static void Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "cdstudio-wizard-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            GuideTexts();
            LibraryStarts(folder);
            LibraryPhotos(folder);
            WizardFlow(folder);
            DemoFlow();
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
        string calibration = WizardBurnGuide.Text(WizardExportKind.Calibration, @"C:\x\disco-de-prueba-1.wav");
        Require(calibration.Contains("disco-de-prueba-1.cue") && calibration.Contains("foto"), "calibration guide ends with the photo");
    }

    private static void LibraryStarts(string folder)
    {
        CdCalibrationLibrary library = new(Path.Combine(folder, "starts.json"));
        CdMediaIdentity tdk = new(TdkLeadIn, "79m59s74f", 359849, false, "AAAA-1111");
        CdCalibrationEntry unknown = library.FindOrStart(tdk);
        Require(unknown is { Round: CdSpiralPlan.SearchRound, Status: CdCalibrationStatus.InProgress, IsPhoto: true },
            "an unknown batch starts with the search disc");
        CdCalibrationEntry cmc = library.FindOrStart(new("97m26s66f", "79m59s69f", 359844, false, "CWLHT-1744 DL14"));
        Require(cmc.Round == CdSpiralPlan.FineRound && Math.Abs(cmc.InnerRadiusMm - 25.278) < 0.01,
            "a CMC batch starts at the fine disc from its preset");
        bool rejected = false;
        try { library.FindOrStart(tdk with { RingCode = "" }); } catch (ArgumentException) { rejected = true; }
        Require(rejected, "a batch without ring code is not accepted");

        library.Save(unknown with { Status = CdCalibrationStatus.Done, Round = 3, InnerRadiusMm = 25.1, OuterRadiusMm = 58.0 });
        Require(library.FindOrStart(tdk with { RingCode = "aaaa 1111" }).Status == CdCalibrationStatus.Done,
            "the same ring code typed differently finds the calibrated batch");
        CdCalibrationEntry sibling = library.FindOrStart(tdk with { RingCode = "BBBB-2222" });
        Require(sibling is { Round: CdSpiralPlan.FineRound, Status: CdCalibrationStatus.InProgress, InnerRadiusMm: 25.1, OuterRadiusMm: 58.0 },
            "another mould with the same ATIP starts at the fine disc from the calibrated one");
        Require(new CdMediaIdentity("97m26s66f", "x", 1, false).KnownFactory == "CMC Magnetics", "known factory is named");

        // A batch calibrated with the ring discs of 1.8.x is calibrated again, and is no sibling to start from.
        CdMediaIdentity old = new("97m10s00f", "79m59s74f", 359849, false, "OLD-1");
        library.Save(new CdCalibrationEntry(old.Key, old.LeadInTime, old.LeadOutTime, old.Sectors, false,
            CdCalibrationStatus.Done, 4, 24.9, 57.4, DateTimeOffset.Now, RingCode: "OLD-1"));
        CdCalibrationEntry again = library.FindOrStart(old);
        Require(again is { IsPhoto: true, Status: CdCalibrationStatus.InProgress, Round: CdSpiralPlan.SearchRound }
            && again.Note.Contains("anillos"), "a ring-disc calibration is done again with photos: " + again.Note);
        Require(library.FindOrStart(old with { RingCode = "OLD-2" }).Round == CdSpiralPlan.SearchRound,
            "a ring-disc calibration is not a starting point");
    }

    private static void LibraryPhotos(string folder)
    {
        CdCalibrationLibrary library = new(Path.Combine(folder, "photos.json"));
        CdCalibrationEntry entry = library.FindOrStart(new(TdkLeadIn, "79m59s74f", 359849, false, RingCode));
        CdPhotoResult search = new(true, 25.07, 57.95, "Medido.", false, 0.3, 0.3, 9000, 500, false, 1);
        entry = library.ApplyPhoto(entry, search);
        Require(entry is { Round: CdSpiralPlan.FineRound, InnerRadiusMm: 25.07, OuterRadiusMm: 57.95, Status: CdCalibrationStatus.InProgress },
            "the search photo leads to the fine disc");
        CdPhotoResult twisted = new(true, 25.0712, 57.9488, "Medido.", false, 0.9, 0.9, 300, 1, true, 0.05);
        entry = library.ApplyPhoto(entry, twisted);
        Require(entry is { Round: 3, Status: CdCalibrationStatus.InProgress }, "a much twisted fine disc asks for one more");
        CdCalibrationEntry undone = library.UndoLastPhoto(entry);
        Require(undone is { Round: CdSpiralPlan.FineRound, InnerRadiusMm: 25.07, History.Count: 1 }, "a photo can be taken back");
        CdPhotoResult straight = new(true, 25.07113, 57.94861, "Medido.", false, 0.9, 0.9, 12, 0.8, true, 0.04);
        entry = library.ApplyPhoto(undone, straight);
        Require(entry is { Status: CdCalibrationStatus.Done, InnerRadiusMm: 25.07113 }, "a nearly straight fine disc finishes");
        CdCalibrationEntry restarted = library.Restart(entry);
        Require(restarted is { Round: CdSpiralPlan.SearchRound, Status: CdCalibrationStatus.InProgress, History.Count: 0 },
            "the calibration can start again");
        bool refused = false;
        try { library.ApplyPhoto(restarted, search with { Success = false, Message = "No se ve" }); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused, "a failed photo is not applied");

        // Photos are combined: an unsure photo of a nearly straight disc asks for another photo of the same disc
        // (nothing new to burn), and the two together finish, leaning on the surer one.
        entry = library.ApplyPhoto(restarted, search);
        CdPhotoResult glary = new(true, 25.0722, 57.9478, "Medido.", false, 0.9, 0.9, 14, 400, true, 0.5);
        entry = library.ApplyPhoto(entry, glary);
        Require(entry is { Round: CdSpiralPlan.FineRound, InnerRadiusMm: 25.07, OuterRadiusMm: 57.95, Status: CdCalibrationStatus.InProgress, History.Count: 2 },
            "an unsure photo asks for another photo of the same disc");
        CdPhotoResult clear = new(true, 25.07113, 57.94861, "Medido.", false, 0.9, 0.9, 32, 20, true, 0.04);
        entry = library.ApplyPhoto(entry, clear);
        Require(entry.Status == CdCalibrationStatus.Done && entry.InnerRadiusMm > 25.07113 && entry.InnerRadiusMm - 25.07113 < 0.00001,
            $"two photos of the same disc are combined, leaning on the surer one ({entry.InnerRadiusMm:F6})");
    }

    private static void WizardFlow(string folder)
    {
        (double t0, double t1) = (25.0731, 57.9468);
        CdAtipInfo atip = new(TdkLeadIn, "79m59s74f", 359849, false);
        FakeBurner burner = new(atip);
        string libraryPath = Path.Combine(folder, "library.json");
        WizardViewModel wizard = new(new FakeProbe(atip), burner, new CdCalibrationLibrary(libraryPath), (_, _) => true);

        wizard.DetectDiscCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Require(wizard.NeedsRingCode && wizard.Calibration is null, "detection asks for the ring code: " + wizard.StatusText);
        Require(wizard.BatchText.Contains(TdkLeadIn), "the factory code is shown");
        wizard.RingCode = RingCode;
        wizard.ConfirmRingCodeCommand.Execute(null);
        Require(wizard.Calibration is { Round: CdSpiralPlan.SearchRound } && wizard.NeedsCalibration && !wizard.NeedsRingCode,
            "the ring code starts the batch calibration: " + wizard.StatusText);
        Require(!wizard.NextCommand.CanExecute(null), "an uncalibrated batch cannot continue");
        Require(wizard.ShowExamples && wizard.ExampleFirst is not null && wizard.ExampleSecond is not null,
            "the examples of the test disc are shown");

        string exports = Path.Combine(folder, "exportado");
        Directory.CreateDirectory(exports);
        wizard.ExportCalibrationAsync(exports).GetAwaiter().GetResult();
        string wave = Path.Combine(exports, "disco-de-prueba-1.wav");
        Require(File.Exists(wave) && new FileInfo(wave).Length > 359_000L * 2352, "the test disc is exported: " + wizard.StatusText);
        Require(File.ReadAllText(Path.ChangeExtension(wave, ".cue")).Contains("disco-de-prueba-1.wav"), "the CUE points at the WAV");
        Directory.Delete(exports, recursive: true);

        int discs = 0;
        while (wizard.NeedsCalibration)
        {
            Require(++discs <= 4, "the calibration settles within four test discs: " + wizard.StatusText);
            wizard.BurnCalibrationDiscCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            OpticalBurnRequest request = burner.Last ?? throw new InvalidOperationException("no calibration burn");
            Require(request.MediaKind == OpticalBurnMediaKind.CdAudio && request.RequiredCdAtip == atip && request.EjectOnSuccess,
                $"test disc {discs} burns a guarded CD audio track");
            Require(request.WriteSpeed?.SectorsPerSecond == 300, "the slowest write speed is chosen");

            CdSpiralPlan plan = new(wizard.Calibration!.RulerRecord);
            (CdPhotoImage photo, List<CdPhotoPoint> rim) = SyntheticPhoto.Take(plan, t0, t1, 
                new PhotoConditions(40 + discs, Contrast: 0.15, Noise: 0.01));
            wizard.LoadPhoto(photo, Display(photo));
            wizard.RimSearch.GetAwaiter().GetResult();
            Require(wizard.ShowPhoto && wizard.RimIsAuto && wizard.RimOutline.Count > 0 && wizard.MeasurePhotoCommand.CanExecute(null),
                "the photo is shown with its edge found alone: " + wizard.StatusText);
            if (discs % 2 == 0)
            {
                // The hand-marked path stays: drop the edge found alone and mark it.
                wizard.MarkRimByHandCommand.Execute(null);
                Require(!wizard.RimIsAuto && !wizard.MeasurePhotoCommand.CanExecute(null), "marking by hand starts from no points");
                foreach (CdPhotoPoint point in rim) wizard.AddRimPoint(point.X, point.Y);
                Require(wizard.RimOutline.Count > 0 && wizard.MeasurePhotoCommand.CanExecute(null), "the marked edge is drawn");
            }
            wizard.MeasurePhotoCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Require(wizard.Calibration!.History.Count == discs, $"photo {discs} measured: " + wizard.StatusText);
        }
        Require(wizard.IsCalibrated && discs <= 3, $"the batch is calibrated with {discs} test discs: " + wizard.StatusText);
        double twist = CdPhotoAnalyzer.TwistBetween(wizard.Calibration!.InnerRadiusMm, wizard.Calibration.OuterRadiusMm, t0, t1, 359849);
        Require(twist < 4, $"the calibrated picture is nearly straight ({twist:F2} deg)");
        Require(new CdCalibrationLibrary(libraryPath).Find(new(TdkLeadIn, "79m59s74f", 359849, false, RingCode))?.Status
            == CdCalibrationStatus.Done, "the calibration is saved for the batch");
        Require(wizard.NextCommand.CanExecute(null) && wizard.ShowDesignPreview, "a calibrated batch can continue");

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
        Require(wizard.CanMoveImage, "the picture can be dragged on the preview");
        ImageSource before = wizard.Preview!;
        wizard.MoveImageBy(0.1, -0.05);
        wizard.MoveImageBy(5, 0);
        Require(Math.Abs(wizard.OffsetX - WizardViewModel.MaxOffset) < 1e-9 && Math.Abs(wizard.OffsetY + 0.05) < 1e-9,
            $"dragging moves the picture, within the disc ({wizard.OffsetX}, {wizard.OffsetY})");
        Require(!ReferenceEquals(before, wizard.Preview), "dragging redraws the preview");
        wizard.ZoomImageBy(100);
        Require(wizard.Scale == WizardViewModel.MaxScale, "the wheel size stops at the largest size");
        wizard.SetImageScale(0.001);
        Require(wizard.Scale == WizardViewModel.MinScale && WizardViewModel.MinScale <= 0.05,
            "dragging a corner shrinks the picture down to a logo size");
        Require(wizard.ImageCorners.Count == 4 && wizard.ImageCorners.All(c => Math.Abs(c.X - wizard.ImageCentre.X) < 0.05),
            "the corners of a small picture sit next to its centre");
        wizard.CenterImageCommand.Execute(null);
        Require(wizard.OffsetX == 0 && wizard.OffsetY == 0, "the picture can be centred again");
        wizard.Scale = 1.2;
        wizard.NextCommand.Execute(null);
        Require(wizard.IsBurnStep && wizard.SummaryText.Contains("datos + imagen"), "the burn step shows the summary");

        burner.Last = null;
        wizard.BurnCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        OpticalBurnRequest final = burner.Last ?? throw new InvalidOperationException("no final burn: " + wizard.StatusText);
        Require(final.MediaKind == OpticalBurnMediaKind.CdData && final.ContentLength == 359847L * 2048,
            $"the final CD is a full Mode 1 data disc ({final.ContentLength})");
        Require(burner.ProducedBytes == final.ContentLength, $"the data + image stream is produced completely ({burner.ProducedBytes}): {wizard.StatusText}");
    }

    /// <summary>The demo calibrates its simulated disc from the example photos, and its burns burn nothing.</summary>
    private static void DemoFlow()
    {
        WizardViewModel demo = WizardViewModel.CreateDemo((_, _) => true);
        Require(demo.IsDemo, "the demo says so");
        demo.DetectDiscCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        demo.RingCode = "DEMO";
        demo.ConfirmRingCodeCommand.Execute(null);
        Require(demo.NeedsCalibration && demo.UseDemoPhotoCommand.CanExecute(null), "the demo offers the example photo: " + demo.StatusText);
        int discs = 0;
        while (demo.NeedsCalibration)
        {
            Require(++discs <= 4, "the demo calibration settles: " + demo.StatusText);
            demo.BurnCalibrationDiscCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            demo.UseDemoPhotoCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Require(demo.HasPhoto, "the example photo is loaded: " + demo.StatusText);
            demo.RimSearch.GetAwaiter().GetResult();
            // The example photo is 1500 px for 128 mm: the disc edge (60 mm) is 703 px from the centre.
            for (int k = 0; k < 8; k++)
            {
                double a = (2 * Math.PI * k / 8) + 0.3;
                demo.AddRimPoint(750 + (703.125 * Math.Cos(a)), 750 + (703.125 * Math.Sin(a)));
            }
            demo.MeasurePhotoCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Require(demo.Calibration!.History.Count == discs, $"demo photo {discs} measured: " + demo.StatusText);
        }
        double twist = CdPhotoAnalyzer.TwistBetween(demo.Calibration!.InnerRadiusMm, demo.Calibration.OuterRadiusMm,
            DemoDrive.TrueInnerRadiusMm, DemoDrive.TrueOuterRadiusMm, DemoDrive.Atip.LeadOutSectors);
        Require(demo.IsCalibrated && twist < 4, $"the demo disc is calibrated ({twist:F1} deg): " + demo.StatusText);
    }

    private static BitmapSource Display(CdPhotoImage photo)
    {
        byte[] pixels = photo.Gray.Select(v => (byte)Math.Clamp(v * 255, 0, 255)).ToArray();
        return BitmapSource.Create(photo.Width, photo.Height, 96, 96, PixelFormats.Gray8, null, pixels, photo.Width);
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
