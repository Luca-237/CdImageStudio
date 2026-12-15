using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiscImageStudio.Burning;
using DiscImageStudio.Cd;
using DiscImageStudio.Core;
using DiscImageStudio.Services;
using DiscImageStudio.ViewModels;

namespace DiscImageStudio.Wizard;

/// <summary>
/// Step-by-step flow for one CD-R TDK 80 min: detect the disc and its batch, calibrate it with
/// photographed test discs when needed, pick the mode and content, place the picture and burn. The panel on
/// the right shows the design preview, or during calibration the examples and the photo being marked.
/// </summary>
public sealed partial class WizardViewModel : ObservableObject
{
    public const int StepDisc = 0, StepMode = 1, StepContent = 2, StepDesign = 3, StepBurn = 4;

    private static readonly string[] StepTitles = ["1. Disco", "2. Modo", "3. Archivos", "4. Diseño", "5. Grabar"];

    private readonly IOpticalDriveProbe _probe;
    private readonly IOpticalDiscBurner _burner;
    private readonly CdCalibrationLibrary _library;
    private readonly Func<string, string, bool> _confirm;
    private CancellationTokenSource? _burnCancellation;
    private BitmapSource? _picture;
    private BitmapSource? _composite;
    private CdDataLayoutPlan? _dataPlan;
    private string? _dataPlanError;

    public WizardViewModel(Func<string, string, bool> confirm)
        : this(new ImapiOpticalDriveProbe(), new WindowsImapiBurner(), new CdCalibrationLibrary(), confirm)
    {
    }

    /// <summary>
    /// The demo: a simulated burner with a blank CD-R always in the tray, calibrations kept apart from the real
    /// ones (and forgotten each time the demo opens), and example photos of the test discs.
    /// </summary>
    public static WizardViewModel CreateDemo(Func<string, string, bool> confirm)
    {
        string path = DemoDrive.LibraryPath;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
        }
        DemoDrive drive = new();
        WizardViewModel demo = new(drive, drive, new CdCalibrationLibrary(path), confirm) { IsDemo = true };
        demo.StatusText = "Demostración: la grabadora y el disco son simulados y no se graba nada. Empezá con «Detectar disco».";
        return demo;
    }

    /// <summary>Simulated burner and disc; nothing is burned.</summary>
    public bool IsDemo { get; private init; }

    internal WizardViewModel(IOpticalDriveProbe probe, IOpticalDiscBurner burner, CdCalibrationLibrary library,
        Func<string, string, bool> confirm)
    {
        _probe = probe;
        _burner = burner;
        _library = library;
        _confirm = confirm;
        Steps = StepTitles;
        RefreshPreview();
    }

    public IReadOnlyList<string> Steps { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiscStep), nameof(IsModeStep), nameof(IsContentStep), nameof(IsDesignStep),
        nameof(IsBurnStep), nameof(StepHeading), nameof(NextLabel), nameof(ShowExamples), nameof(ShowPhoto),
        nameof(ShowDesignPreview), nameof(CanMoveImage))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    private int _stepIndex;

    public bool IsDiscStep => StepIndex == StepDisc;
    public bool IsModeStep => StepIndex == StepMode;
    public bool IsContentStep => StepIndex == StepContent;
    public bool IsDesignStep => StepIndex == StepDesign;
    public bool IsBurnStep => StepIndex == StepBurn;
    public string StepHeading => StepTitles[StepIndex];
    public string NextLabel => StepIndex == StepBurn ? "Listo" : "Siguiente";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand), nameof(DetectDiscCommand),
        nameof(BurnCalibrationDiscCommand), nameof(MeasurePhotoCommand), nameof(BurnCommand), nameof(UseDemoPhotoCommand),
        nameof(ConfirmRingCodeCommand), nameof(UndoPhotoCommand), nameof(RestartCalibrationCommand), nameof(FindRimCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText = "Poné un CD-R virgen en la grabadora y tocá «Detectar disco».";
    [ObservableProperty] private ImageSource? _preview;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _progressText = string.Empty;

    // Step 1: disc and calibration.
    [ObservableProperty] private string _driveText = "Sin detectar";
    [ObservableProperty] private string _mediaText = string.Empty;
    [ObservableProperty] private string _batchText = string.Empty;
    [ObservableProperty] private string _calibrationText = string.Empty;
    [ObservableProperty] private string _roundInstructions = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsCalibration), nameof(IsCalibrated), nameof(HasReadings), nameof(ReadingsText),
        nameof(CanUndoFinalPhoto), nameof(ShowExamples), nameof(ShowPhoto), nameof(ShowDesignPreview))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BurnCalibrationDiscCommand), nameof(MeasurePhotoCommand),
        nameof(UndoPhotoCommand), nameof(RestartCalibrationCommand), nameof(UseDemoPhotoCommand))]
    private CdCalibrationEntry? _calibration;

    public bool NeedsCalibration => Calibration is { Status: CdCalibrationStatus.InProgress };
    public bool IsCalibrated => Calibration is { Status: CdCalibrationStatus.Done };

    /// <summary>Photos already measured for this batch, one line per disc, oldest first.</summary>
    public bool HasReadings => Calibration is { History.Count: > 0 };

    public string ReadingsText => Calibration is { } entry
        ? string.Join(Environment.NewLine, entry.History.Select(reading => reading.Describe()))
        : string.Empty;

    /// <summary>A finished calibration whose last photo can still be taken back.</summary>
    public bool CanUndoFinalPhoto => IsCalibrated && HasReadings;

    /// <summary>Code printed in the clear hub of the disc; with the ATIP it identifies the batch.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmRingCodeCommand))]
    private string _ringCode = string.Empty;

    /// <summary>The disc was read but its ring code is not confirmed yet.</summary>
    [ObservableProperty] private bool _needsRingCode;

    // Calibration photo.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhoto), nameof(ShowExamples), nameof(ShowPhoto), nameof(ShowDesignPreview))]
    [NotifyCanExecuteChangedFor(nameof(MeasurePhotoCommand))]
    private BitmapSource? _photo;

    private CdPhotoImage? _photoData;

    public bool HasPhoto => Photo is not null;

    /// <summary>Points of the disc edge marked on the photo, in photo pixels.</summary>
    public ObservableCollection<CdPhotoPoint> RimPoints { get; } = [];

    /// <summary>The ellipse through the marked points, to check them against the photo.</summary>
    [ObservableProperty] private IReadOnlyList<CdPhotoPoint> _rimOutline = [];

    [ObservableProperty] private string _rimText = string.Empty;

    /// <summary>The edge points were found by the program (not marked by hand).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRimManual))]
    private bool _rimIsAuto;

    public bool IsRimManual => !RimIsAuto;

    /// <summary>Red over the parts of the photo left out of the measurement (reflections, rainbow).</summary>
    [ObservableProperty] private BitmapSource? _photoMask;

    // Examples next to the calibration step.
    [ObservableProperty] private BitmapSource? _exampleFirst;
    [ObservableProperty] private BitmapSource? _exampleSecond;
    [ObservableProperty] private string _exampleFirstCaption = string.Empty;
    [ObservableProperty] private string _exampleSecondCaption = string.Empty;
    private (int Round, double R0, double R1)? _examplesFor;

    public bool ShowExamples => StepIndex == StepDisc && NeedsCalibration && !HasPhoto;
    public bool ShowPhoto => StepIndex == StepDisc && NeedsCalibration && HasPhoto;
    public bool ShowDesignPreview => !ShowExamples && !ShowPhoto;

    private OpticalBurnDevice? _device;
    private CdMediaIdentity? _identity;

    // Step 2: mode.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImageOnly))]
    private bool _isDataMode;

    public bool IsImageOnly
    {
        get => !IsDataMode;
        set => IsDataMode = !value;
    }

    // Step 3: files.
    [ObservableProperty] private string _dataFolder = string.Empty;
    [ObservableProperty] private bool _filesAtOuterRing;
    [ObservableProperty] private string _capacityText = "Elegí la carpeta con la música o los archivos.";
    [ObservableProperty] private double _capacityFraction;
    [ObservableProperty] private string _volumeLabel = "MI_ALBUM";

    // Step 4: design.
    [ObservableProperty] private string _imagePath = string.Empty;
    [ObservableProperty] private double _scale = 1.0;
    [ObservableProperty] private double _rotation;

    /// <summary>Where the picture sits on the disc, as a fraction of the disc width; dragged on the preview.</summary>
    public double OffsetX { get; private set; }
    public double OffsetY { get; private set; }

    /// <summary>Places the picture (clamped inside the disc) and redraws once for both axes.</summary>
    private void SetOffset(double x, double y)
    {
        OffsetX = Math.Clamp(x, -MaxOffset, MaxOffset);
        OffsetY = Math.Clamp(y, -MaxOffset, MaxOffset);
        OnPropertyChanged(nameof(OffsetX));
        OnPropertyChanged(nameof(OffsetY));
    }
    [ObservableProperty] private double _brightness;
    [ObservableProperty] private bool _photoDither = true;

    // Step 5: burn.
    [ObservableProperty] private string _summaryText = string.Empty;
    [ObservableProperty] private bool _isBurning;

    partial void OnIsDataModeChanged(bool value) => RefreshDataPlan();
    partial void OnIsBusyChanged(bool value) => NotifyExportState();
    private void NotifyExportState()
    {
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(CanExportCalibration));
    }
    partial void OnDataFolderChanged(string value) => RefreshDataPlan();
    partial void OnFilesAtOuterRingChanged(bool value) => RefreshDataPlan();
    partial void OnScaleChanged(double value)
    {
        OnPropertyChanged(nameof(ScaleSlider));
        OnPropertyChanged(nameof(ScaleText));
        RecomposeAndPreview();
    }
    partial void OnRotationChanged(double value) => RecomposeAndPreview();
    partial void OnBrightnessChanged(double value) => RefreshPreview();
    partial void OnCalibrationChanged(CdCalibrationEntry? oldValue, CdCalibrationEntry? newValue)
    {
        NotifyExportState();
        UpdateCalibrationTexts();
        RefreshDataPlan();
        // A new disc to photograph: the photo of the previous one no longer applies.
        if (oldValue?.Key != newValue?.Key || oldValue?.Round != newValue?.Round || oldValue?.Status != newValue?.Status)
            ClearPhoto();
        RefreshExamples();
    }

    private CdDiscParameters Disc => Calibration?.DiscParameters
        ?? new CdDiscParameters(24.9, 57.8, 359849, UsableSectors: 359847);

    private ToneProfile Tone => new(PhotoDither ? 0.75 : 0, ToneProfile.TwoLevels, Math.Round(Brightness));

    // ---------------------------------------------------------------- navigation

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Back()
    {
        int target = StepIndex - 1;
        if (target == StepContent && !IsDataMode) target--;
        StepIndex = Math.Max(StepDisc, target);
    }

    private bool CanGoBack() => StepIndex > StepDisc && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        if (StepIndex == StepContent && _dataPlan is null)
        {
            StatusText = _dataPlanError ?? "Elegí una carpeta con archivos antes de seguir.";
            return;
        }
        if (StepIndex == StepDesign && _picture is null)
        {
            StatusText = "Elegí la imagen del disco antes de seguir.";
            return;
        }
        int target = StepIndex + 1;
        if (target == StepContent && !IsDataMode) target++;
        StepIndex = Math.Min(StepBurn, target);
        if (StepIndex == StepBurn) SummaryText = BuildSummary();
    }

    private bool CanGoNext() => !IsBusy && StepIndex < StepBurn && (StepIndex != StepDisc || IsCalibrated);

    // ---------------------------------------------------------------- step 1

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task DetectDiscAsync()
    {
        IsBusy = true;
        StatusText = "Leyendo la grabadora y el disco…";
        try
        {
            IReadOnlyList<OpticalBurnDevice> devices = await _burner.GetDevicesAsync();
            OpticalDriveProbeResult probe = await _probe.ProbeAsync(devices.FirstOrDefault()?.Id);
            _device = devices.FirstOrDefault(d => d.Id == probe.Drive?.Id) ?? devices.FirstOrDefault()
                ?? throw new InvalidOperationException("No se encontró ninguna grabadora de CD.");
            DriveText = probe.Drive is { } drive ? $"{drive.Vendor} {drive.Product}".Trim() : _device.DisplayName;
            OpticalDriveMediaInfo media = probe.Media
                ?? throw new InvalidOperationException("No hay disco en la grabadora, o todavía no terminó de cargarlo.");
            _identity = CdMediaIdentity.From(media.Atip)
                ?? throw new InvalidOperationException($"El disco ({media.ProfileName}) no es un CD-R/RW grabable.");
            MediaText = $"{media.ProfileName} · {(media.State == OpticalDiscState.Blank ? "virgen" : "NO está virgen")}"
                + $" · {_identity.Sectors:N0} sectores ({_identity.LeadOutTime})";
            BatchText = $"Código de fábrica (ATIP): {_identity.LeadInTime}"
                + (_identity.KnownFactory is { } factory ? $" · {factory}" : " · fábrica sin medición previa");
            // The ATIP alone does not identify the batch: wait for the ring code (kept from the last disc).
            Calibration = null;
            NeedsRingCode = true;
            _blank = media.State == OpticalDiscState.Blank;
            StatusText = _blank
                ? "Escribí el código del anillo central de este disco y tocá «Usar este código»."
                : "Atención: el disco no está virgen. Para grabar hace falta un CD-R nuevo.";
        }
        catch (Exception exception)
        {
            StatusText = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool _blank;

    [RelayCommand(CanExecute = nameof(CanConfirmRingCode))]
    private void ConfirmRingCode()
    {
        CdMediaIdentity identity = _identity!.WithRingCode(RingCode);
        if (!identity.HasRingCode)
        {
            StatusText = "El código del anillo parece incompleto: copialo entero, con letras y números.";
            return;
        }
        _identity = identity;
        Calibration = _library.FindOrStart(identity);
        NeedsRingCode = false;
        BatchText = $"Código de fábrica (ATIP): {identity.LeadInTime} · anillo: {identity.RingCode}"
            + (identity.KnownFactory is { } factory ? $" · {factory}" : string.Empty);
        StatusText = !_blank ? "Atención: el disco no está virgen. Para grabar hace falta un CD-R nuevo."
            : IsCalibrated ? "Lote calibrado. Podés seguir."
            : Calibration.History.Count > 0
                ? $"Calibración en curso: va el disco de prueba {Calibration.Round}. Si ya lo grabaste, cargá su foto; si no, grabalo."
            : Calibration.IsSearchRound
                ? "Lote nuevo: se calibra con 2 o 3 discos de prueba y una foto de cada uno. Seguí las instrucciones."
                : "Lote nuevo de una fábrica conocida: se calibra con 1 o 2 discos de prueba y una foto de cada uno.";
    }

    private bool CanConfirmRingCode() => !IsBusy && _identity is not null && RingCode.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanBurnCalibration))]
    private async Task BurnCalibrationDiscAsync()
    {
        CdCalibrationEntry entry = Calibration!;
        if (!_confirm("Grabar disco de calibración",
            $"Se va a grabar el disco de prueba {entry.Round} en el CD-R que está en la grabadora. "
            + $"Ese disco queda solo para calibrar. Verificá que el código del anillo central sea «{entry.RingCode}». ¿Continuar?"))
            return;
        bool burned = await RunBurnAsync($"Disco de prueba {entry.Round}", async token =>
        {
            OpticalMediaCapacity capacity = await _burner.GetMediaCapacityAsync(_device!.Id, OpticalBurnMediaKind.CdAudio, token);
            RequireSameBatch(capacity);
            CdRulerRecord record = entry.RulerRecord;
            record = record with { UsableSectors = StreamBurnCapacity.Resolve(record.UsableSectors ?? record.Sectors,
                capacity.WritableSectors, OpticalBurnMediaKind.CdAudio) };
            ICdCalibrationDisc plan = CdCalibrationLibrary.CreateDisc(record);
            return new OpticalBurnRequest(_device.Id, OpticalBurnMediaKind.CdAudio, plan.Nominal.TotalBytes,
                (output, cancel) => CdTrackGenerator.GenerateRulerToStream(plan, output, interleave: true,
                    cancellationToken: cancel, audioByteOrder: CdAudioByteOrder.LittleEndian),
                await SlowestSpeedAsync(OpticalBurnMediaKind.CdAudio, token))
            {
                RequiredCdAtip = capacity.CdAtip,
                EjectOnSuccess = true,
            };
        });
        if (burned)
            StatusText = $"Disco de prueba {entry.Round} grabado. La bandeja se abre sola: sacale una foto como dicen los consejos "
                + "y cargala con «Cargar foto del disco»."
                + (IsDemo ? " En la demostración, tocá «Usar foto de ejemplo (demo)»." : string.Empty);
    }

    private bool CanBurnCalibration() => !IsBusy && NeedsCalibration && _device is not null;

    // ---------------------------------------------------------------- calibration photo

    /// <summary>Loads the photo of the test disc; the edge is marked on it next.</summary>
    public void LoadPhoto(string path)
    {
        try
        {
            BitmapDecoder decoder = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            BitmapSource frame = decoder.Frames[0];
            LoadPhoto(ToPhoto(frame), frame);
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or FileFormatException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            StatusText = $"No se pudo abrir la foto: {exception.Message}";
        }
    }

    internal void LoadPhoto(CdPhotoImage data, BitmapSource display)
    {
        if (Math.Min(data.Width, data.Height) < 1000)
        {
            StatusText = "La foto es muy chica. Usá la cámara del celular sin recortar, con el disco ocupando casi toda la foto.";
            return;
        }
        _photoData = data;
        RimPoints.Clear();
        RimIsAuto = false;
        Photo = display;
        PhotoMask = MaskOverlay(data);
        UpdateRim();
        RimSearch = FindRimAsync();
    }

    /// <summary>The search for the disc edge started by the last photo (finished when there is none).</summary>
    internal Task RimSearch { get; private set; } = Task.CompletedTask;

    /// <summary>Counts the user's own changes to the edge points, so a search that ends later does not undo them.</summary>
    private int _rimEdits;

    /// <summary>Looks for the disc edge alone; when it is not clear, the user marks it by hand.</summary>
    private async Task FindRimAsync()
    {
        CdPhotoImage? data = _photoData;
        if (data is null) return;
        IsBusy = true;
        StatusText = "Buscando el borde del disco…";
        int edits = _rimEdits;
        try
        {
            CdRimDetection found = await Task.Run(() => CdPhotoAnalyzer.DetectRim(data));
            if (!ReferenceEquals(data, _photoData) || edits != _rimEdits) return;
            RimPoints.Clear();
            if (found.Points.Count >= 5)
                foreach (CdPhotoPoint point in found.Points) RimPoints.Add(point);
            RimIsAuto = RimPoints.Count > 0;
            UpdateRim();
            string reflections = data.UnreliableFraction >= 0.005
                ? string.Create(CultureInfo.CurrentCulture,
                    $" Lo rojo ({data.UnreliableFraction:P0} de la foto) son reflejos que no se usan para medir.")
                : string.Empty;
            StatusText = found.Message + reflections;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanFindRim))]
    private Task FindRim() => FindRimAsync();

    private bool CanFindRim() => !IsBusy && _photoData is not null;

    /// <summary>Drops the edge the program found, to mark it by hand.</summary>
    [RelayCommand]
    private void MarkRimByHand()
    {
        _rimEdits++;
        RimPoints.Clear();
        RimIsAuto = false;
        UpdateRim();
        StatusText = "Marcá el borde de afuera del disco: tocá sobre el borde en 6 a 10 lugares repartidos alrededor.";
    }

    public void AddRimPoint(double x, double y)
    {
        if (_photoData is null || x < 0 || y < 0 || x >= _photoData.Width || y >= _photoData.Height) return;
        _rimEdits++;
        if (RimIsAuto)
        {
            // A touch on the photo means the edge found alone is not right: start marking by hand.
            RimPoints.Clear();
            RimIsAuto = false;
        }
        RimPoints.Add(new CdPhotoPoint(x, y));
        UpdateRim();
    }

    [RelayCommand(CanExecute = nameof(CanRemoveLastRimPoint))]
    private void RemoveLastRimPoint()
    {
        if (RimPoints.Count == 0) return;
        _rimEdits++;
        RimPoints.RemoveAt(RimPoints.Count - 1);
        UpdateRim();
    }

    [RelayCommand]
    private void ClearPhoto()
    {
        _photoData = null;
        RimPoints.Clear();
        RimIsAuto = false;
        Photo = null;
        PhotoMask = null;
        UpdateRim();
    }

    private void UpdateRim()
    {
        RimOutline = RimPoints.Count >= 5 ? CdPhotoAnalyzer.RimOutline(RimPoints.ToList()) : [];
        RimText = RimIsAuto
            ? "El programa encontró el borde solo (línea verde). Si sigue el borde del disco, tocá «Medir la foto». "
              + "Si no, tocá «Marcar a mano» (o tocá directamente sobre el borde en la foto) y marcalo en 6 a 10 lugares."
            : RimPoints.Count switch
        {
            0 => "Tocá el borde de afuera del disco, en la foto, en 6 a 10 lugares repartidos alrededor.",
            < 5 => $"Puntos marcados: {RimPoints.Count}. Faltan {5 - RimPoints.Count} como mínimo.",
            _ => $"Puntos marcados: {RimPoints.Count}. La línea verde tiene que seguir el borde del disco; si no, "
                + "borrá el último punto y marcalo mejor. Después tocá «Medir la foto».",
        };
        MeasurePhotoCommand.NotifyCanExecuteChanged();
        RemoveLastRimPointCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanMeasurePhoto))]
    private async Task MeasurePhotoAsync()
    {
        CdCalibrationEntry entry = Calibration!;
        CdPhotoImage data = _photoData!;
        List<CdPhotoPoint> rim = RimPoints.ToList();
        IsBusy = true;
        StatusText = "Midiendo la foto… (tarda unos segundos)";
        try
        {
            CdSpiralPlan plan = (CdSpiralPlan)CdCalibrationLibrary.CreateDisc(entry.RulerRecord);
            CdPhotoResult result = await Task.Run(() => Measure(plan, data, rim));
            if (!result.Success)
            {
                StatusText = result.Message;
                return;
            }
            Calibration = _library.ApplyPhoto(entry, result);
            string mirrored = result.Mirrored ? " (la foto estaba espejada; se tuvo en cuenta)" : string.Empty;
            StatusText = IsCalibrated
                ? string.Create(CultureInfo.CurrentCulture,
                    $"¡Lote calibrado!{mirrored} El disco de prueba estaba girado {result.MeasuredTwistDegrees:N0}° y quedó corregido. Ya podés grabar tus CDs con este lote.")
                : entry.IsSearchRound
                    ? $"Medido{mirrored}. Ahora va el disco de ajuste: poné otro CD-R del mismo lote y grabalo."
                    : string.Create(CultureInfo.CurrentCulture,
                        $"Medido{mirrored}: el disco estaba girado {result.MeasuredTwistDegrees:N0}° entre el centro y el borde. Falta un disco de ajuste más para confirmar la corrección: grabalo y sacale una foto.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            StatusText = exception.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Demo only: a photo of the test disc as the simulated disc would show it.</summary>
    [RelayCommand(CanExecute = nameof(CanUseDemoPhoto))]
    private async Task UseDemoPhotoAsync()
    {
        CdCalibrationEntry entry = Calibration!;
        IsBusy = true;
        StatusText = "Preparando la foto de ejemplo…";
        try
        {
            const int size = 1500;
            CdSpiralPlan plan = (CdSpiralPlan)CdCalibrationLibrary.CreateDisc(entry.RulerRecord);
            byte[] pixels = await Task.Run(() => CdSpiralPreview.Render(plan, DemoDrive.TrueInnerRadiusMm,
                DemoDrive.TrueOuterRadiusMm, size, supersample: 2, halfWidthMm: 64, background: 25));
            BitmapSource display = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
            display.Freeze();
            // The edge search that follows takes the busy flag itself.
            IsBusy = false;
            LoadPhoto(new CdPhotoImage(size, size, Array.ConvertAll(pixels, value => value / 255f)), display);
        }
        catch (InvalidOperationException exception)
        {
            IsBusy = false;
            StatusText = exception.Message;
        }
    }

    private bool CanRemoveLastRimPoint() => !RimIsAuto && RimPoints.Count > 0;

    private bool CanUseDemoPhoto() => IsDemo && !IsBusy && NeedsCalibration;

    private bool CanMeasurePhoto() => !IsBusy && NeedsCalibration && _photoData is not null && RimPoints.Count >= 5;

    /// <summary>Takes back the last photo and returns to the disc it came from. Burns nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanUndoPhoto))]
    private void UndoPhoto()
    {
        CdCalibrationEntry entry = Calibration!;
        CdPhotoReading last = entry.History[^1];
        string later = entry.Status == CdCalibrationStatus.Done
            ? string.Empty
            : " Si después grabaste otro disco de prueba, ese disco deja de servir: se dibujó con lo que midió esta foto.";
        if (!_confirm("Deshacer la última foto",
            $"Se descarta lo que midió la foto del disco {last.Round} y volvés a ese disco para cargar otra foto. No se graba nada.{later}\n\n¿Continuar?"))
            return;
        try
        {
            Calibration = _library.UndoLastPhoto(entry);
            StatusText = $"Disco {last.Round} otra vez: sacale otra foto (con otra luz o más de frente) y cargala.";
        }
        catch (InvalidOperationException exception)
        {
            StatusText = exception.Message;
        }
    }

    private bool CanUndoPhoto() => !IsBusy && Calibration is { History.Count: > 0 };

    [RelayCommand(CanExecute = nameof(CanRestartCalibration))]
    private void RestartCalibration()
    {
        CdCalibrationEntry entry = Calibration!;
        if (!_confirm("Empezar la calibración de nuevo",
            "La calibración de este lote vuelve al primer disco de prueba. Los discos de prueba ya grabados dejan de servir "
            + "(salvo el primero, si le sacás otra foto).\n\n¿Continuar?"))
            return;
        Calibration = _library.Restart(entry);
        StatusText = $"Volvimos al disco de prueba {Calibration.Round}.";
    }

    private bool CanRestartCalibration() => !IsBusy && Calibration is { } entry
        && (entry.History.Count > 0 || entry.Status == CdCalibrationStatus.Done);

    private void UpdateCalibrationTexts()
    {
        CdCalibrationEntry? entry = Calibration;
        if (entry is null)
        {
            CalibrationText = RoundInstructions = string.Empty;
            return;
        }
        string radii = string.Create(CultureInfo.InvariantCulture,
            $"radio interior {entry.InnerRadiusMm:F6} mm, exterior {entry.OuterRadiusMm:F6} mm");
        CalibrationText = entry.Status == CdCalibrationStatus.Done
            ? $"Calibrado ({radii})."
            : $"Calibración en curso: disco de prueba {entry.Round} ({(entry.IsSearchRound ? "búsqueda" : "ajuste")}). "
              + (entry.Note.Length > 0 ? entry.Note + "." : string.Empty);
        RoundInstructions = (entry.IsSearchRound
                ? "Este disco tiene dos zonas con una media luna oscura dibujada de muchas maneras distintas: casi todo se ve como "
                  + "remolinos finos, y en alguna parte de cada zona el remolino se afloja. Es normal; no hay que elegir nada. "
                : "Este disco tiene una media luna oscura en toda la cara grabada, con anillos que alternan claro y oscuro. "
                  + "Si la calibración ya está cerca, el borde de la media luna sale casi derecho; si no, se enrosca. ")
            + "Sacale una foto con el celular: el disco apoyado sobre algo oscuro y liso, la cara grabada hacia arriba, el "
            + "celular bien de frente (paralelo al disco) y el disco ocupando casi toda la foto. Luz pareja y de costado, "
            + "sin flash y sin que se refleje una lámpara o una ventana sobre el disco. Pasá la foto a la PC sin recortarla.";
    }

    /// <summary>Examples of how the current test disc looks, drawn the same way the burner draws it.</summary>
    private void RefreshExamples()
    {
        if (Calibration is not { Status: CdCalibrationStatus.InProgress } entry)
        {
            _examplesFor = null;
            ExampleFirst = ExampleSecond = null;
            return;
        }
        if (_examplesFor == (entry.Round, entry.InnerRadiusMm, entry.OuterRadiusMm)) return;
        _examplesFor = (entry.Round, entry.InnerRadiusMm, entry.OuterRadiusMm);
        try
        {
            CdRulerRecord record = entry.RulerRecord;
            CdSpiralPlan plan = (CdSpiralPlan)CdCalibrationLibrary.CreateDisc(record);
            if (entry.IsSearchRound)
            {
                ExampleFirst = Example(plan, record.InnerRadiusMm - 0.12, record.OuterRadiusMm - 0.2);
                ExampleSecond = Example(plan, record.InnerRadiusMm + 0.15, record.OuterRadiusMm + 0.1);
                ExampleFirstCaption = "Así puede verse el disco de búsqueda: remolinos finos y, en cada zona, una parte donde se aflojan.";
                ExampleSecondCaption = "Otro lote: los remolinos se aflojan en otro lugar. Cualquiera de los dos sirve.";
            }
            else
            {
                ExampleFirst = Example(plan, record.InnerRadiusMm + 0.003, record.OuterRadiusMm - 0.004);
                ExampleSecond = Example(plan, record.InnerRadiusMm, record.OuterRadiusMm);
                ExampleFirstCaption = "Disco de ajuste todavía torcido: la media luna se enrosca. Sirve igual: la foto mide cuánto.";
                ExampleSecondCaption = "Disco de ajuste bien calibrado: la media luna sale derecha del centro al borde.";
            }
        }
        catch (InvalidOperationException)
        {
            ExampleFirst = ExampleSecond = null;
        }
    }

    private static BitmapSource Example(CdSpiralPlan plan, double t0, double t1)
    {
        const int size = 300;
        byte[] pixels = CdSpiralPreview.Render(plan, t0, t1, size);
        BitmapSource bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Measures with the reflections left out; when that does not give a precise measure, the whole photo is
    /// tried too (a dye of an unusual colour could be taken for a reflection) and the better result is kept.
    /// </summary>
    internal static CdPhotoResult Measure(CdSpiralPlan plan, CdPhotoImage data, IReadOnlyList<CdPhotoPoint> rim)
    {
        CdPhotoResult result = CdPhotoAnalyzer.Analyze(plan, data, rim);
        if ((result.Success && result.PreciseFit) || data.Unreliable is null) return result;
        CdPhotoResult whole = CdPhotoAnalyzer.Analyze(plan, data.WithoutMask(), rim);
        if (whole.Success && (whole.PreciseFit || !result.Success)) return whole;
        return result;
    }

    /// <summary>Colour photo with the reflections marked (see <see cref="CdPhotoImage.FromBgra"/>).</summary>
    internal static CdPhotoImage ToPhoto(BitmapSource source)
    {
        FormatConvertedBitmap converted = new(source, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth, height = converted.PixelHeight, stride = width * 4;
        byte[] pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        return CdPhotoImage.FromBgra(width, height, pixels, stride);
    }

    /// <summary>A small red-on-transparent picture of the pixels left out, stretched over the photo.</summary>
    private static BitmapSource? MaskOverlay(CdPhotoImage photo)
    {
        if (photo.Unreliable is not { } mask) return null;
        int factor = Math.Max(1, Math.Max(photo.Width, photo.Height) / 700);
        int width = photo.Width / factor, height = photo.Height / factor;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int marked = 0;
                for (int j = 0; j < factor; j++)
                    for (int i = 0; i < factor; i++)
                        if (mask[(((y * factor) + j) * photo.Width) + (x * factor) + i]) marked++;
                if (marked == 0) continue;
                int p = ((y * width) + x) * 4;
                byte alpha = (byte)(150 * marked / (factor * factor));
                pixels[p + 2] = alpha; // premultiplied red
                pixels[p + 3] = alpha;
            }
        BitmapSource overlay = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
        overlay.Freeze();
        return overlay;
    }

    /// <summary>Brightness 0..1 of a photo.</summary>
    internal static CdPhotoImage ToGray(BitmapSource source)
    {
        FormatConvertedBitmap converted = new(source, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth, height = converted.PixelHeight, stride = width * 4;
        byte[] pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        float[] gray = new float[width * height];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 4;
            gray[i] = ((0.114f * pixels[p]) + (0.587f * pixels[p + 1]) + (0.299f * pixels[p + 2])) / 255f;
        }
        return new CdPhotoImage(width, height, gray);
    }

    private void RequireSameBatch(OpticalMediaCapacity capacity)
    {
        if (CdMediaIdentity.From(capacity.CdAtip) is { } loaded && _identity is not null && loaded.AtipKey != _identity.AtipKey)
            throw new InvalidOperationException("El disco de la grabadora es de otro lote. Volvé a tocar «Detectar disco».");
    }

    // ---------------------------------------------------------------- step 3

    public void SetDataFolder(string folder) => DataFolder = folder;

    private void RefreshDataPlan()
    {
        _dataPlan = null;
        _dataPlanError = null;
        if (IsDataMode && Directory.Exists(DataFolder))
        {
            try
            {
                _dataPlan = CdDataImageGenerator.PrepareLayout(DataFolder, Disc, SafeLabel(), FilesAtOuterRing);
                long total = Disc.OutputSectors;
                long drawing = _dataPlan.DrawingSectors;
                CapacityFraction = 1 - (double)drawing / total;
                CapacityText = string.Create(CultureInfo.CurrentCulture,
                    $"Archivos: {(total - drawing) * 2048 / 1_048_576.0:N0} MB de {total * 2048 / 1_048_576.0:N0} MB. "
                    + $"Queda para el dibujo el {100.0 * drawing / total:N0} % del disco.");
            }
            catch (Exception exception)
            {
                _dataPlanError = "No entran los archivos o la carpeta no se puede leer: " + exception.Message;
                CapacityText = _dataPlanError;
                CapacityFraction = 1;
            }
        }
        RefreshPreview();
    }

    private string SafeLabel()
    {
        string label = new(VolumeLabel.ToUpperInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(16).ToArray());
        return label.Length == 0 ? "CD_IMAGE" : label;
    }

    // ---------------------------------------------------------------- step 4

    public void SetImage(string path)
    {
        try
        {
            _picture = WizardArtwork.Load(path);
            ImagePath = path;
            SetOffset(0, 0);
            OnPropertyChanged(nameof(CanMoveImage));
            RecomposeAndPreview();
            BurnCommand.NotifyCanExecuteChanged();
            NotifyExportState();
            StatusText = "Arrastrá el dibujo sobre la vista previa para ubicarlo; con la rueda del mouse cambiás el tamaño.";
        }
        catch (Exception exception)
        {
            StatusText = "No se pudo abrir la imagen: " + exception.Message;
        }
    }

    /// <summary>The picture can be dragged on the preview: design step, with a picture loaded.</summary>
    public bool CanMoveImage => IsDesignStep && _picture is not null;

    /// <summary>Moves the picture by a fraction of the disc width, as dragged on the preview.</summary>
    public void MoveImageBy(double dx, double dy)
    {
        if (!CanMoveImage) return;
        SetOffset(OffsetX + dx, OffsetY + dy);
        RecomposeAndPreview();
    }

    /// <summary>Grows or shrinks the picture, as with the mouse wheel on the preview.</summary>
    public void ZoomImageBy(double factor)
    {
        if (CanMoveImage) Scale = Math.Clamp(Scale * factor, MinScale, MaxScale);
    }

    /// <summary>Sets the size, as when a corner of the picture is dragged on the preview.</summary>
    public void SetImageScale(double scale)
    {
        if (CanMoveImage) Scale = Math.Clamp(scale, MinScale, MaxScale);
    }

    /// <summary>
    /// Down to 4 % of the disc width (about 5 mm): small enough for a logo in the free ring next to the files.
    /// </summary>
    public const double MinScale = 0.04, MaxScale = 2.5, MaxOffset = 0.6;

    /// <summary>The size slider works on a logarithmic scale, so small sizes are as easy to set as large ones.</summary>
    public double ScaleSlider
    {
        get => Math.Log(Scale);
        set => Scale = Math.Clamp(Math.Exp(value), MinScale, MaxScale);
    }

    public double MinScaleSlider => Math.Log(MinScale);

    public double MaxScaleSlider => Math.Log(MaxScale);

    /// <summary>Size of the picture's short side, in millimetres on the disc and as a share of the disc width.</summary>
    public string ScaleText => string.Create(CultureInfo.CurrentCulture,
        $"Tamaño: {Scale * 2 * CdDiscParameters.StandardImageOuterRadiusMm:N0} mm ({Scale:P0} del ancho del disco)");

    /// <summary>Centre of the picture on the preview, from 0 to 1 across.</summary>
    public Point ImageCentre => new(0.5 + OffsetX, 0.5 + OffsetY);

    /// <summary>Corners of the picture on the preview, from 0 to 1 across (empty without a picture).</summary>
    public IReadOnlyList<Point> ImageCorners
    {
        get
        {
            if (_picture is null) return [];
            // As WizardArtwork.Compose places it: the short side covers the disc at scale 1, turned about its centre.
            double shortSide = Math.Min(_picture.PixelWidth, (double)_picture.PixelHeight);
            double halfWidth = _picture.PixelWidth / shortSide * Scale / 2, halfHeight = _picture.PixelHeight / shortSide * Scale / 2;
            double angle = Rotation * Math.PI / 180, cos = Math.Cos(angle), sin = Math.Sin(angle);
            Point centre = ImageCentre;
            return [.. new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) }.Select(c =>
            {
                double x = c.Item1 * halfWidth, y = c.Item2 * halfHeight;
                return new Point(centre.X + (x * cos) - (y * sin), centre.Y + (x * sin) + (y * cos));
            })];
        }
    }

    [RelayCommand]
    private void CenterImage()
    {
        SetOffset(0, 0);
        RecomposeAndPreview();
    }

    private void RecomposeAndPreview()
    {
        _composite = WizardArtwork.Compose(_picture, Scale, Rotation, OffsetX, OffsetY, 520);
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        _composite ??= WizardArtwork.Compose(_picture, Scale, Rotation, OffsetX, OffsetY, 520);
        List<(double, double)> files = [];
        if (_dataPlan is { } plan)
        {
            CdDiscParameters disc = Disc;
            double start = disc.RadiusFromByte(plan.DrawingStartLba * (long)CdDiscParameters.BytesPerSector);
            double end = disc.RadiusFromByte(plan.DrawingEndLbaExclusive * (long)CdDiscParameters.BytesPerSector);
            files.Add((disc.InnerRadiusMm, start));
            files.Add((end, disc.OutputOuterRadiusMm));
        }
        Preview = WizardArtwork.RenderPreview(_composite, Disc, files, Brightness);
    }

    // ---------------------------------------------------------------- step 5

    private string BuildSummary() =>
        $"Disco: {MediaText}\nLote: {BatchText}\n{CalibrationText}\n"
        + (IsDataMode ? $"Modo: datos + imagen ({DataFolder}, archivos {(FilesAtOuterRing ? "afuera" : "adentro")})\n"
            : "Modo: solo imagen (se graba como CD de audio, suena a ruido)\n")
        + $"Imagen: {Path.GetFileName(ImagePath)}\nVelocidad: la más baja que acepte la grabadora.";

    [RelayCommand(CanExecute = nameof(CanBurn))]
    private async Task BurnAsync()
    {
        if (!_confirm("Grabar el CD",
            $"Antes de grabar, mirá el anillo central del disco: el código tiene que ser «{_identity?.RingCode}». "
            + "Si es otro, cancelá y volvé a detectar el disco (otro molde se calibra aparte).\n\n"
            + "Se va a grabar el CD-R de la grabadora. No se puede deshacer y el disco no se puede volver a usar. ¿Continuar?"))
            return;
        BitmapSource composite = WizardArtwork.Compose(_picture, Scale, Rotation, OffsetX, OffsetY, WizardArtwork.CompositeSize);
        string compositePath = WizardArtwork.SaveComposite(composite);
        bool dataMode = IsDataMode;
        string folder = DataFolder, label = SafeLabel();
        bool outer = FilesAtOuterRing;
        ToneProfile tone = Tone;
        await RunBurnAsync("CD personalizado", async token =>
        {
            OpticalBurnMediaKind kind = dataMode ? OpticalBurnMediaKind.CdData : OpticalBurnMediaKind.CdAudio;
            OpticalMediaCapacity capacity = await _burner.GetMediaCapacityAsync(_device!.Id, kind, token);
            RequireSameBatch(capacity);
            CdDiscParameters disc = Calibration!.DiscParameters;
            disc = disc with
            {
                SourceImageOuterRadiusMm = disc.SamplingImageOuterRadiusMm,
                UsableSectors = StreamBurnCapacity.Resolve(disc.OutputSectors, capacity.WritableSectors, kind),
            };
            OpticalBurnRequest request = BurnViewModel.CreateCdBurnRequest(compositePath, disc,
                dataMode ? folder : null, label, outer, interleave: true, tone, _device.Id,
                await SlowestSpeedAsync(kind, token));
            return request with
            {
                EjectOnSuccess = true,
                RequiredCdAtip = kind == OpticalBurnMediaKind.CdAudio ? capacity.CdAtip : null,
            };
        });
    }

    private bool CanBurn() => !IsBusy && IsCalibrated && _device is not null && _picture is not null;

    [RelayCommand]
    private void CancelBurn()
    {
        _burnCancellation?.Cancel();
        ProgressText = "Deteniendo… no saques el disco.";
    }

    private async Task<OpticalWriteSpeed?> SlowestSpeedAsync(OpticalBurnMediaKind kind, CancellationToken token)
    {
        IReadOnlyList<OpticalWriteSpeed> speeds = await _burner.GetSupportedWriteSpeedsAsync(_device!.Id, kind, token);
        return speeds.Count == 0 ? null : speeds.MinBy(speed => speed.SectorsPerSecond);
    }

    /// <summary>Burns what <paramref name="prepare"/> builds; true when the disc was written.</summary>
    private async Task<bool> RunBurnAsync(string what, Func<CancellationToken, Task<OpticalBurnRequest>> prepare)
    {
        IsBusy = IsBurning = true;
        Progress = 0;
        ProgressText = "Preparando…";
        using CancellationTokenSource cancellation = new();
        _burnCancellation = cancellation;
        try
        {
            OpticalBurnRequest request = await prepare(cancellation.Token);
            Progress<OpticalBurnProgress> progress = new(value =>
            {
                Progress = value.Fraction;
                ProgressText = string.Create(CultureInfo.CurrentCulture,
                    $"{value.Fraction:P0} · {value.CompletedBytes / 1_048_576.0:N0} de {value.TotalBytes / 1_048_576.0:N0} MB");
            });
            OpticalBurnResult result = await _burner.BurnAsync(request, progress, cancellation.Token);
            Progress = 1;
            ProgressText = $"Terminado en {result.Elapsed:mm\\:ss}.";
            StatusText = $"{what}: grabado. La bandeja se abre sola.";
            return true;
        }
        catch (OperationCanceledException)
        {
            ProgressText = "Cancelado.";
            StatusText = $"{what}: cancelado. Si ya había empezado a escribir, ese disco puede quedar inservible.";
            return false;
        }
        catch (Exception exception)
        {
            ProgressText = "Error.";
            StatusText = $"{what}: no se pudo grabar. {exception.Message}";
            return false;
        }
        finally
        {
            _burnCancellation = null;
            IsBusy = IsBurning = false;
        }
    }

    // ---------------------------------------------------------------- export for another burner

    /// <summary>Mode of the disc being designed, for the export and its guide.</summary>
    internal WizardExportKind ExportKind => IsDataMode ? WizardExportKind.DataAndImage : WizardExportKind.ImageOnly;

    public bool CanExport => !IsBusy && IsCalibrated && _picture is not null;

    public bool CanExportCalibration => !IsBusy && NeedsCalibration;

    /// <summary>Last guide written next to an export, so the window can open it.</summary>
    [ObservableProperty] private string? _lastGuidePath;

    /// <summary>
    /// Writes the designed disc as files another burner takes as they are: WAV + CUE for picture only,
    /// a Mode 1 ISO for data + picture, plus COMO-GRABAR.txt for that mode.
    /// </summary>
    public async Task ExportAsync(string folder)
    {
        if (!CanExport) return;
        BitmapSource composite = WizardArtwork.Compose(_picture, Scale, Rotation, OffsetX, OffsetY, WizardArtwork.CompositeSize);
        string compositePath = WizardArtwork.SaveComposite(composite);
        WizardExportKind kind = ExportKind;
        string label = SafeLabel(), source = DataFolder;
        bool outer = FilesAtOuterRing;
        ToneProfile tone = Tone;
        CdDiscParameters disc = Calibration!.DiscParameters;
        disc = disc with { SourceImageOuterRadiusMm = disc.SamplingImageOuterRadiusMm };
        string output = Path.Combine(folder, label + (kind == WizardExportKind.DataAndImage ? ".iso" : ".wav"));
        await RunExportAsync("Exportación del CD", kind, output, (progress, token) =>
        {
            if (kind == WizardExportKind.DataAndImage)
            {
                CdDataLayoutPlan plan = CdDataImageGenerator.PrepareLayout(source, disc, label, outer);
                CdDataImageGenerator.Generate(compositePath, output, disc, plan, progress, token, tone);
            }
            else
            {
                CdTrackGenerator.Generate(compositePath, output, disc, interleave: true, writeCue: true, progress, token, tone);
            }
        });
    }

    /// <summary>Writes the current test disc as WAV + CUE with its guide.</summary>
    public async Task ExportCalibrationAsync(string folder)
    {
        if (!CanExportCalibration) return;
        CdCalibrationEntry entry = Calibration!;
        ICdCalibrationDisc plan;
        try
        {
            plan = CdCalibrationLibrary.CreateDisc(entry.RulerRecord);
        }
        catch (InvalidOperationException exception)
        {
            StatusText = exception.Message;
            return;
        }
        string output = Path.Combine(folder, $"disco-de-prueba-{entry.Round}.wav");
        await RunExportAsync($"Disco de prueba {entry.Round}", WizardExportKind.Calibration, output,
            (progress, token) => CdTrackGenerator.GenerateRuler(plan, output, interleave: true, progress, token));
    }

    /// <summary>Writes an export with its guide; true when the file is complete.</summary>
    private async Task<bool> RunExportAsync(string what, WizardExportKind kind, string output,
        Action<Action<CdProgress>, CancellationToken> generate)
    {
        IsBusy = IsBurning = true;
        Progress = 0;
        ProgressText = "Generando el archivo…";
        using CancellationTokenSource cancellation = new();
        _burnCancellation = cancellation;
        try
        {
            IProgress<CdProgress> report = new Progress<CdProgress>(value =>
            {
                Progress = value.Fraction;
                ProgressText = string.Create(CultureInfo.CurrentCulture,
                    $"Generando {value.Fraction:P0} · {value.CompletedBytes / 1_048_576.0:N0} de {value.TotalBytes / 1_048_576.0:N0} MB");
            });
            await Task.Run(() => generate(report.Report, cancellation.Token), cancellation.Token);
            LastGuidePath = WizardBurnGuide.Save(Path.GetDirectoryName(output)!, kind, output);
            Progress = 1;
            ProgressText = "Archivo listo.";
            StatusText = $"{what}: exportado en {Path.GetDirectoryName(output)}. Seguí la guía {WizardBurnGuide.FileName} de esa carpeta.";
            return true;
        }
        catch (OperationCanceledException)
        {
            ProgressText = "Cancelado.";
            StatusText = $"{what}: exportación cancelada. Borrá el archivo a medio hacer de esa carpeta.";
            return false;
        }
        catch (Exception exception)
        {
            ProgressText = "Error.";
            StatusText = $"{what}: no se pudo exportar. {exception.Message}";
            return false;
        }
        finally
        {
            _burnCancellation = null;
            IsBusy = IsBurning = false;
        }
    }

    private bool IsIdle() => !IsBusy;
}
