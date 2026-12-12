using System;
using System.Collections.Generic;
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
/// ruler discs when needed, pick the mode and content, place the picture and burn. The preview
/// on the right is redrawn after every change.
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
        nameof(IsBurnStep), nameof(StepHeading), nameof(NextLabel))]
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
        nameof(BurnCalibrationDiscCommand), nameof(ApplyCalibrationCommand), nameof(RepeatRoundCommand), nameof(BurnCommand),
        nameof(ConfirmRingCodeCommand), nameof(UndoReadingCommand), nameof(RestartReadingsCommand))]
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
    [NotifyPropertyChangedFor(nameof(NeedsCalibration), nameof(IsCalibrated), nameof(IsSectorRound),
        nameof(IsLineRound), nameof(InnerChoiceLabel), nameof(OuterChoiceLabel), nameof(HasReadings),
        nameof(ReadingsText), nameof(CanCorrectFinalReading))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BurnCalibrationDiscCommand),
        nameof(ApplyCalibrationCommand), nameof(RepeatRoundCommand), nameof(UndoReadingCommand),
        nameof(RestartReadingsCommand))]
    private CdCalibrationEntry? _calibration;

    public bool NeedsCalibration => Calibration is { Status: CdCalibrationStatus.InProgress };
    public bool IsCalibrated => Calibration is { Status: CdCalibrationStatus.Done };
    public bool IsSectorRound => Calibration?.Round == 3;
    public bool IsLineRound => Calibration?.Round == CdLinePlan.LineRound;
    public string InnerChoiceLabel => IsLineRound ? "Zona de adentro: línea" : "Zona de adentro: anillo";
    public string OuterChoiceLabel => IsLineRound ? "Zona de afuera: línea" : "Zona de afuera: anillo";

    /// <summary>Numbers already typed for this batch, one line per disc, oldest first.</summary>
    public bool HasReadings => Calibration is { History.Count: > 0 };

    public string ReadingsText => Calibration is { } entry
        ? string.Join(Environment.NewLine, entry.History.Select(reading => reading.Describe()))
        : string.Empty;

    /// <summary>A finished calibration whose last reading (the round 4 lines) can still be typed again.</summary>
    public bool CanCorrectFinalReading => IsCalibrated && HasReadings;

    /// <summary>Code printed in the clear hub of the disc; with the ATIP it identifies the batch.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmRingCodeCommand))]
    private string _ringCode = string.Empty;

    /// <summary>The disc was read but its ring code is not confirmed yet.</summary>
    [ObservableProperty] private bool _needsRingCode;

    [ObservableProperty] private string _ringA = string.Empty;
    [ObservableProperty] private string _sectorA = "1";
    [ObservableProperty] private string _ringB = string.Empty;
    [ObservableProperty] private string _sectorB = "1";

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
    partial void OnScaleChanged(double value) => RecomposeAndPreview();
    partial void OnRotationChanged(double value) => RecomposeAndPreview();
    partial void OnBrightnessChanged(double value) => RefreshPreview();
    partial void OnCalibrationChanged(CdCalibrationEntry? value)
    {
        NotifyExportState();
        UpdateCalibrationTexts();
        RefreshDataPlan();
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
            : _library.CanRestart(Calibration)
                ? $"Calibración en curso: va la ronda {Calibration.Round} de {Calibration.TotalRounds}. Si ya tenés ese disco "
                  + "grabado, escribí sus números; si no, grabalo."
            : Calibration.Round > 1 ? $"Lote nuevo: se calibra en {Calibration.TotalRounds - Calibration.Round + 1} discos. Seguí las instrucciones."
            : "Lote nuevo: se calibra en 4 discos de prueba. Seguí las instrucciones.";
    }

    private bool CanConfirmRingCode() => !IsBusy && _identity is not null && RingCode.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanBurnCalibration))]
    private async Task BurnCalibrationDiscAsync()
    {
        CdCalibrationEntry entry = Calibration!;
        if (!_confirm("Grabar disco de calibración",
            $"Se va a grabar el disco de prueba de la ronda {entry.Round} en el CD-R que está en la grabadora. "
            + $"Ese disco queda solo para calibrar. Verificá que el código del anillo central sea «{entry.RingCode}». ¿Continuar?"))
            return;
        bool burned = await RunBurnAsync($"Disco de calibración, ronda {entry.Round}", async token =>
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
        if (burned && Calibration is { } current && current.Key == entry.Key)
        {
            Calibration = _library.MarkNewDiscReady(current);
            StatusText = $"Disco de la ronda {entry.Round} grabado. La bandeja se abre sola: sacalo, miralo con buena luz "
                + "y escribí lo que ves.";
        }
        if (Calibration is not null) UpdateCalibrationTexts();
    }

    private bool CanBurnCalibration() => !IsBusy && NeedsCalibration && _device is not null;

    [RelayCommand(CanExecute = nameof(CanApplyCalibration))]
    private void ApplyCalibration()
    {
        try
        {
            string what = IsLineRound ? "línea" : "anillo";
            CdRulerChoice inner = new(ParseRing(RingA, what, "zona de adentro"), IsSectorRound ? ParseSector(SectorA) : 1);
            CdRulerChoice outer = new(ParseRing(RingB, what, "zona de afuera"), IsSectorRound ? ParseSector(SectorB) : 1);
            CdCalibrationEntry entry = Calibration!;
            if (entry.NeedsNewDisc && !_confirm("¿Son números del disco nuevo?",
                $"Elegiste grabar otra vez la ronda {entry.Round}: los números tienen que salir del disco NUEVO de esa ronda. "
                + "Los del disco viejo ya no sirven, porque se dibujó con otros datos.\n\n"
                + "Si todavía no lo grabaste, cancelá y tocá «Grabar disco de prueba». Si solo querías corregir un número que "
                + "escribiste mal, cancelá y tocá «Corregir el número anterior».\n\n¿Los números son del disco nuevo?"))
                return;
            Calibration = _library.ApplyRound(entry, inner, outer);
            RingA = RingB = string.Empty;
            SectorA = SectorB = "1";
            StatusText = IsCalibrated
                ? "¡Lote calibrado! Ya podés grabar tus CDs con este lote."
                : CdCalibrationLibrary.AdviceAfter(Calibration)
                  ?? $"Listo. Ahora va la ronda {Calibration.Round}: si ya tenés ese disco grabado, escribí sus números; "
                     + "si no, poné otro CD-R del mismo lote y grabalo.";
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or ArgumentException)
        {
            StatusText = exception.Message;
        }
    }

    private bool CanApplyCalibration() => !IsBusy && Calibration is not null;

    [RelayCommand(CanExecute = nameof(CanRepeatRound))]
    private void RepeatRound()
    {
        CdCalibrationEntry entry = Calibration!;
        int previous = Math.Max(1, entry.Round - 1);
        if (!_confirm("Grabar otra vez la ronda anterior",
            $"Se vuelve a la ronda {previous} para grabar un disco NUEVO de esa ronda, centrado en lo que se midió hasta ahora. "
            + $"El disco de la ronda {previous} que ya tenés deja de servir para esta calibración.\n\n"
            + "Si en realidad escribiste mal un número, no hace falta gastar un disco: cancelá y tocá «Corregir el número "
            + "anterior».\n\n¿Grabar un disco nuevo de la ronda anterior?"))
            return;
        Calibration = _library.RepeatPreviousRound(entry);
        StatusText = $"Volvemos a la ronda {Calibration.Round}: grabá un disco NUEVO de esa ronda en un CD-R del mismo lote "
            + "y escribí lo que ves en ese disco.";
    }

    /// <summary>Round 1 has no previous round: burning it again would draw the same disc.</summary>
    private bool CanRepeatRound() => !IsBusy && Calibration is { Status: CdCalibrationStatus.InProgress, Round: > 1 };

    /// <summary>Takes back the last numbers typed and returns to the disc they came from. Burns nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanUndoReading))]
    private void UndoReading()
    {
        CdCalibrationEntry entry = Calibration!;
        CdCalibrationReading last = entry.History[^1];
        string later = entry.Status == CdCalibrationStatus.Done
            ? string.Empty
            : " Si después de escribirlos grabaste otro disco de prueba, ese disco deja de servir: se dibujó a partir de "
              + "los números que vas a cambiar.";
        if (!_confirm("Corregir el número anterior",
            $"Se borran los números de la ronda {last.Round} ({last.Describe()}) y volvés a esa ronda para escribirlos de nuevo "
            + $"mirando el mismo disco. No se graba nada.{later}\n\n¿Continuar?"))
            return;
        try
        {
            Calibration = _library.UndoLastReading(entry);
            RingA = Number(last.InnerRing);
            RingB = Number(last.OuterRing);
            SectorA = last.InnerSector.ToString(CultureInfo.InvariantCulture);
            SectorB = last.OuterSector.ToString(CultureInfo.InvariantCulture);
            StatusText = $"Ronda {last.Round} otra vez, con el mismo disco: corregí los números y tocá «Calcular».";
        }
        catch (InvalidOperationException exception)
        {
            StatusText = exception.Message;
        }
    }

    private bool CanUndoReading() => !IsBusy && Calibration is { History.Count: > 0 };

    /// <summary>Goes back to the first disc so the numbers of the discs already burned are typed again. Burns nothing.</summary>
    [RelayCommand(CanExecute = nameof(CanRestartReadings))]
    private void RestartReadings()
    {
        CdCalibrationEntry entry = Calibration!;
        CdCalibrationStart start = _library.StartOf(entry);
        if (!_confirm("Volver a escribir todo desde la primera ronda",
            $"La calibración de este lote vuelve a la ronda {start.Round}, sin grabar nada. Después escribí, en orden, los números "
            + "de los discos de prueba que ya grabaste.\n\n"
            + "Importante: cada disco se dibujó a partir de los números del anterior, así que tenés que poner los mismos números "
            + "que pusiste la primera vez (o los que se vean mirando de nuevo cada disco). Si cambiás uno, los discos que vienen "
            + "después dejan de servir y hay que grabarlos otra vez.\n\n¿Continuar?"))
            return;
        Calibration = _library.RestartReadings(entry);
        RingA = RingB = string.Empty;
        SectorA = SectorB = "1";
        StatusText = $"Volvimos a la ronda {Calibration.Round}. Tomá el disco de prueba de esa ronda, escribí lo que ves y tocá "
            + "«Calcular»; seguí igual con los siguientes.";
    }

    private bool CanRestartReadings() => !IsBusy && Calibration is { } entry && _library.CanRestart(entry);

    private static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture).Replace('.', ',');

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
            : $"Calibración en curso: va la ronda {entry.Round} de {entry.TotalRounds}. "
              + (entry.NeedsNewDisc ? "Hay que grabar un disco NUEVO de esta ronda. " : string.Empty)
              + (entry.Note.Length > 0 ? entry.Note + "." : string.Empty);
        if (entry.Round == CdLinePlan.LineRound)
        {
            RoundInstructions =
                $"Este disco tiene dos zonas con {CdLinePlan.LinesPerSet} líneas cada una. En cada zona hay solo una que sale "
                + "recta y apunta justo al centro del agujero; las demás se tuercen hacia un lado o el otro. "
                + "Para elegir, apoyá una regla sobre la línea: el borde de la regla tiene que pasar por el medio del agujero. "
                + "Para contar: la línea 1 tiene un bloque grueso en las dos puntas y la línea 2 solo en la punta de afuera; "
                + "seguí contando en ese sentido (cada quinta línea es más gruesa: 5, 10, 15…). Entre la 61 y la 1 queda un hueco "
                + "sin líneas. Si dudás entre dos, poné el medio (por ejemplo 30,5). Si ninguna sale recta, o la recta es una de "
                + "las dos primeras o las dos últimas, revisá primero los números de la ronda 3 con «Corregir el número anterior».";
            return;
        }
        CdRulerRoundSpec spec = CdRulerRoundSpec.ForRound(entry.Round);
        RoundInstructions = entry.Round < 3
            ? $"Mirá la cara grabada con buena luz. Hay dos zonas de anillos finos, agrupados de a {CdRulerPlan.RingsPerGroup} "
              + $"con una raya oscura entre grupos. En cada zona buscá el anillo con partes negras y blancas más marcadas "
              + $"(los demás se ven grises) y contá desde adentro: 1 a {spec.RingsPerZone}. "
              + "Si dudás entre dos, poné el medio (por ejemplo 17,5)."
            : $"Cada zona tiene {spec.RingsPerZone} anillos divididos en {spec.SectorsPerRing} sectores. El sector se reconoce "
              + "por las rayitas de la banda interior de la zona (1 rayita = sector 1, 2 = sector 2…). "
              + "Buscá el pedacito con rayitas más nítidas de cada zona y anotá anillo y sector.";
    }

    private void RequireSameBatch(OpticalMediaCapacity capacity)
    {
        if (CdMediaIdentity.From(capacity.CdAtip) is { } loaded && _identity is not null && loaded.AtipKey != _identity.AtipKey)
            throw new InvalidOperationException("El disco de la grabadora es de otro lote. Volvé a tocar «Detectar disco».");
    }

    private static double ParseRing(string text, string what, string zone)
    {
        if (!double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double ring) || ring < 1)
            throw new FormatException($"Escribí el número de {what} de la {zone}.");
        return ring;
    }

    private static int ParseSector(string text) =>
        int.TryParse(text, out int sector) && sector >= 1 ? sector : throw new FormatException("Escribí el número de sector.");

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
            RecomposeAndPreview();
            BurnCommand.NotifyCanExecuteChanged();
            NotifyExportState();
            StatusText = "Ajustá tamaño, giro y brillo. La vista previa muestra cómo queda la cara grabada.";
        }
        catch (Exception exception)
        {
            StatusText = "No se pudo abrir la imagen: " + exception.Message;
        }
    }

    private void RecomposeAndPreview()
    {
        _composite = WizardArtwork.Compose(_picture, Scale, Rotation, 520);
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        _composite ??= WizardArtwork.Compose(_picture, Scale, Rotation, 520);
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
        BitmapSource composite = WizardArtwork.Compose(_picture, Scale, Rotation, WizardArtwork.CompositeSize);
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
        BitmapSource composite = WizardArtwork.Compose(_picture, Scale, Rotation, WizardArtwork.CompositeSize);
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

    /// <summary>Writes the current ruler round as WAV + CUE with its guide.</summary>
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
        string output = Path.Combine(folder, $"calibracion-ronda{entry.Round}.wav");
        bool exported = await RunExportAsync($"Disco de calibración, ronda {entry.Round}", WizardExportKind.Calibration, output,
            (progress, token) => CdTrackGenerator.GenerateRuler(plan, output, interleave: true, progress, token));
        if (exported && Calibration is { } current && current.Key == entry.Key)
            Calibration = _library.MarkNewDiscReady(current);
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
