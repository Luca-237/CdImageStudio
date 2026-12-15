using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiscImageStudio.Burning;
using DiscImageStudio.Cd;

namespace DiscImageStudio.Wizard;

/// <summary>
/// Identity of a blank CD-R batch. The drive reads the ATIP (lead-in start, stamped per dye/factory;
/// lead-out, the capacity), but the ATIP alone is not enough: two Verbatim CMC batches with the same
/// ATIP 97m26s66f and capacity differ by 3 µm in radius (built-in presets 43437 and 97-26-66), which
/// twists a picture by about 400°. The track geometry comes from the stamper that moulded the disc,
/// identified by the ring code printed in the clear hub ("CD-R 80 CWLHT-1744 DL14"), so the user
/// types that code and it is part of the key.
/// </summary>
public sealed record CdMediaIdentity(string LeadInTime, string LeadOutTime, long Sectors, bool IsRewritable,
    string RingCode = "")
{
    /// <summary>What the drive can check by itself: same factory stamp and capacity.</summary>
    public string AtipKey => $"{(IsRewritable ? "CD-RW" : "CD-R")} {LeadInTime} {LeadOutTime}";

    public string Key => $"{AtipKey} {NormalizeRingCode(RingCode)}";

    public bool HasRingCode => NormalizeRingCode(RingCode).Length >= 4;

    public CdMediaIdentity WithRingCode(string ringCode) => this with { RingCode = ringCode.Trim() };

    /// <summary>Upper-case letters and digits only, so spacing and dashes typed differently still match.</summary>
    public static string NormalizeRingCode(string? code) =>
        new((code ?? string.Empty).ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    public static CdMediaIdentity? From(CdAtipInfo? atip) => atip is null
        ? null
        : new(atip.LeadInTime, atip.LeadOutTime, atip.LeadOutSectors, atip.IsRewritable);

    /// <summary>Factory name, only for lead-in stamps the project has measured discs of.</summary>
    public string? KnownFactory => CdCalibrationLibrary.KnownStarts
        .FirstOrDefault(start => start.LeadInTime == LeadInTime)?.Factory;
}

public enum CdCalibrationStatus
{
    /// <summary>A test disc is pending; <see cref="CdCalibrationEntry.Round"/> is the next disc to burn.</summary>
    InProgress,
    Done,
}

/// <summary>Where a batch calibration started: the round and geometry of its first test disc.</summary>
public sealed record CdCalibrationStart(int Round, double InnerRadiusMm, double OuterRadiusMm);

/// <summary>
/// Numbers typed for a ring disc by versions up to 1.8.2. Kept only so older calibration files still load.
/// </summary>
public sealed record CdCalibrationReading(
    int Round,
    double InnerRadiusMm,
    double OuterRadiusMm,
    double InnerRing,
    int InnerSector,
    double OuterRing,
    int OuterSector,
    DateTimeOffset At);

/// <summary>
/// One photo of a test disc that was measured: the round and geometry the disc was drawn with (enough to
/// rebuild it exactly) and what the photo said.
/// </summary>
public sealed record CdPhotoReading(
    int Round,
    double InnerRadiusMm,
    double OuterRadiusMm,
    double MeasuredInnerRadiusMm,
    double MeasuredOuterRadiusMm,
    double TwistDegrees,
    double UncertaintyDegrees,
    bool Precise,
    DateTimeOffset At)
{
    public string Describe() => Round == CdSpiralPlan.SearchRound
        ? $"Disco {Round} (búsqueda): medido."
        : string.Create(CultureInfo.CurrentCulture,
            $"Disco {Round} (ajuste): estaba girado {TwistDegrees:N0}° entre el centro y el borde{(Precise ? string.Empty : " (medida aproximada)")}.");
}

public sealed record CdCalibrationEntry(
    string Key,
    string LeadInTime,
    string LeadOutTime,
    long Sectors,
    bool IsRewritable,
    CdCalibrationStatus Status,
    int Round,
    double InnerRadiusMm,
    double OuterRadiusMm,
    DateTimeOffset UpdatedAt,
    string Note = "",
    string RingCode = "",
    CdCalibrationStart? Start = null,
    IReadOnlyList<CdCalibrationReading>? Readings = null,
    bool NeedsNewDisc = false,
    string Method = "",
    IReadOnlyList<CdPhotoReading>? Photos = null)
{
    public string AtipKey => $"{(IsRewritable ? "CD-RW" : "CD-R")} {LeadInTime} {LeadOutTime}";

    /// <summary>Calibrated with photos of test discs (from version 1.9). Older entries used ring discs.</summary>
    [JsonIgnore] public bool IsPhoto => Method == CdCalibrationLibrary.PhotoMethod;

    [JsonIgnore] public bool IsSearchRound => Round <= CdSpiralPlan.SearchRound;

    public CdRulerRecord RulerRecord => new(Round, InnerRadiusMm, OuterRadiusMm, Sectors, Math.Max(1, Sectors - 2));

    public CdDiscParameters DiscParameters => new(InnerRadiusMm, OuterRadiusMm, Sectors,
        ImageOuterRadiusMm: CdDiscParameters.StandardImageOuterRadiusMm, UsableSectors: Math.Max(1, Sectors - 2));

    /// <summary>Photos measured so far, oldest first.</summary>
    [JsonIgnore] public IReadOnlyList<CdPhotoReading> History => Photos ?? [];
}

/// <summary>A measured geometry that lets a known factory skip the search disc.</summary>
public sealed record CdKnownStart(string LeadInTime, string Factory, double InnerRadiusMm, double OuterRadiusMm);

/// <summary>
/// Calibrations per disc batch (ATIP + ring code), stored in the user's profile. Every test disc is
/// photographed and measured by <see cref="CdPhotoAnalyzer"/>: a search disc for an unknown batch, then fine
/// discs until the drawing comes out straight. A new ring code of a factory already calibrated (same ATIP), or
/// of a factory with a measured preset, starts at the fine disc. Calibrations made with the ring discs of
/// versions up to 1.8.2 are not used: the batch is calibrated again.
/// </summary>
public sealed class CdCalibrationLibrary
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public const string PhotoMethod = "foto";

    /// <summary>Middle of the 80 min CD-R range: the search disc covers about ±0.6 mm around it.</summary>
    public const double DefaultInnerRadiusMm = 25.05, DefaultOuterRadiusMm = 58.05;

    /// <summary>
    /// A fine disc measured precisely (the phase of the whole half-moon fits the track model) whose photo says it
    /// was this little twisted gives a final geometry; more twisted, one more fine disc checks the correction.
    /// In the simulations a precise fit lands within about a micrometre, some 10 degrees of twist.
    /// </summary>
    public const double DoneTwistDegrees = CdPhotoCombination.DoneTwistDegrees;

    /// <summary>After this many fine discs without settling, something else is wrong (photo, batch).</summary>
    public const int MaxFineDiscs = 4;

    /// <summary>
    /// From the built-in measured presets whose ATIP lead-in is recorded (verbatim-cd-r-cmc-97-26-66
    /// and verbatim-cd-r-cmc-43437, two CMC batches 3 µm apart): a fine disc covers that.
    /// </summary>
    internal static readonly IReadOnlyList<CdKnownStart> KnownStarts =
    [
        new("97m26s66f", "CMC Magnetics", 25.278285, 58.283968),
    ];

    private readonly string _path;
    private readonly Dictionary<string, CdCalibrationEntry> _entries;

    public CdCalibrationLibrary(string? path = null)
    {
        _path = path ?? DefaultPath;
        _entries = Load(_path).ToDictionary(entry => entry.Key, StringComparer.Ordinal);
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DiscImageStudio", "cd-calibraciones.json");

    public IReadOnlyCollection<CdCalibrationEntry> Entries => _entries.Values;

    /// <summary>The photo calibration of this batch, if any.</summary>
    public CdCalibrationEntry? Find(CdMediaIdentity identity) =>
        _entries.TryGetValue(identity.Key, out CdCalibrationEntry? entry) && entry.IsPhoto ? entry : null;

    /// <summary>
    /// The saved entry, or a new one: a fine disc from the latest calibrated batch with the same ATIP (other
    /// stamper, same factory: a few µm apart) or from a measured preset of the factory; otherwise a search disc.
    /// </summary>
    public CdCalibrationEntry FindOrStart(CdMediaIdentity identity)
    {
        if (!identity.HasRingCode)
            throw new ArgumentException("Falta el código del anillo central del disco.", nameof(identity));
        if (Find(identity) is { } existing) return existing;
        (CdCalibrationStart start, string note) = StartFor(identity.AtipKey, identity.LeadInTime, identity.Sectors, except: identity.Key);
        if (_entries.ContainsKey(identity.Key))
            note = "Este lote se había calibrado con los discos de anillos de la versión anterior; se calibra de nuevo con fotos"
                + (note.Length > 0 ? ". " + note : string.Empty);
        return new CdCalibrationEntry(identity.Key, identity.LeadInTime, identity.LeadOutTime, identity.Sectors,
            identity.IsRewritable, CdCalibrationStatus.InProgress, start.Round, start.InnerRadiusMm, start.OuterRadiusMm,
            DateTimeOffset.Now, note, identity.RingCode, start, Method: PhotoMethod);
    }

    public CdCalibrationStart StartOf(CdCalibrationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Start ?? new(CdSpiralPlan.SearchRound, DefaultInnerRadiusMm, DefaultOuterRadiusMm);
    }

    private (CdCalibrationStart Start, string Note) StartFor(string atipKey, string leadInTime, long sectors, string? except)
    {
        CdCalibrationEntry? sibling = _entries.Values
            .Where(entry => entry.Key != except && entry.IsPhoto && entry.Status == CdCalibrationStatus.Done
                && entry.AtipKey == atipKey && entry.Sectors == sectors)
            .MaxBy(entry => entry.UpdatedAt);
        if (sibling is not null)
            return (new(CdSpiralPlan.FineRound, sibling.InnerRadiusMm, sibling.OuterRadiusMm),
                $"Punto de partida: el lote ya calibrado «{sibling.RingCode}» (mismo código de fábrica)");
        CdKnownStart? known = KnownStarts.FirstOrDefault(start => start.LeadInTime == leadInTime);
        return known is not null
            ? (new(CdSpiralPlan.FineRound, known.InnerRadiusMm, known.OuterRadiusMm), $"Punto de partida: preset medido de {known.Factory}")
            : (new(CdSpiralPlan.SearchRound, DefaultInnerRadiusMm, DefaultOuterRadiusMm), string.Empty);
    }

    /// <summary>
    /// Applies what the photo of the current test disc measured. A search disc leads to a fine disc; a fine disc
    /// that was only slightly twisted, and measured precisely, finishes the calibration; otherwise another fine
    /// disc is drawn with the new numbers. Every precise photo of a fine disc of this batch measured the same
    /// track: they are combined (<see cref="CdPhotoCombination"/>), so one photo with glare does not decide alone,
    /// and when the photos are not sure enough yet the same disc asks for another photo instead of finishing.
    /// </summary>
    public CdCalibrationEntry ApplyPhoto(CdCalibrationEntry entry, CdPhotoResult result)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(result);
        if (!entry.IsPhoto || entry.Status != CdCalibrationStatus.InProgress)
            throw new InvalidOperationException("Este lote no tiene una calibración con fotos en curso.");
        if (!result.Success) throw new InvalidOperationException(result.Message);
        List<(int, CdPhotoMeasure)> earlier = entry.History
            .Where(r => r.Round > CdSpiralPlan.SearchRound && r.Precise)
            .Select(r => (r.Round, new CdPhotoMeasure(r.MeasuredInnerRadiusMm, r.MeasuredOuterRadiusMm, r.UncertaintyDegrees)))
            .ToList();
        CdPhotoDecision decision = CdPhotoCombination.Decide(entry.RulerRecord, result, earlier);
        bool done = decision.Step == CdPhotoStep.Done;
        bool newDisc = decision.Step == CdPhotoStep.NextDisc;
        int nextRound = newDisc ? entry.Round + 1 : entry.Round;
        if (newDisc && nextRound - CdSpiralPlan.FineRound >= MaxFineDiscs)
            throw new InvalidOperationException(
                $"Ya van {MaxFineDiscs} discos de ajuste sin que el dibujo quede derecho. Revisá que todos los discos sean del mismo "
                + "lote (mismo código de anillo) y que las fotos estén bien de frente, o empezá la calibración de nuevo.");
        CdRulerRecord next = new(nextRound, decision.InnerRadiusMm, decision.OuterRadiusMm, entry.Sectors, Math.Max(1, entry.Sectors - 2));
        if (newDisc) _ = CreateDisc(next);
        CdPhotoReading reading = new(entry.Round, entry.InnerRadiusMm, entry.OuterRadiusMm, result.InnerRadiusMm,
            result.OuterRadiusMm, entry.IsSearchRound ? result.MeasuredTwistDegrees : decision.TwistDegrees, result.UncertaintyDegrees,
            result.PreciseFit, DateTimeOffset.Now);
        CdCalibrationEntry updated = entry with
        {
            Status = done ? CdCalibrationStatus.Done : CdCalibrationStatus.InProgress,
            Round = next.Round,
            InnerRadiusMm = next.InnerRadiusMm,
            OuterRadiusMm = next.OuterRadiusMm,
            UpdatedAt = reading.At,
            Photos = [.. entry.History, reading],
        };
        Save(updated);
        return updated;
    }

    /// <summary>
    /// Takes back the last photo: the entry returns to the disc it came from, to measure another photo of the
    /// same disc. Nothing is burned. A disc burned after that photo was drawn from it and no longer applies.
    /// </summary>
    public CdCalibrationEntry UndoLastPhoto(CdCalibrationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        IReadOnlyList<CdPhotoReading> history = entry.History;
        if (history.Count == 0) throw new InvalidOperationException("No hay fotos medidas para deshacer.");
        CdPhotoReading last = history[^1];
        CdCalibrationEntry updated = entry with
        {
            Status = CdCalibrationStatus.InProgress,
            Round = last.Round,
            InnerRadiusMm = last.InnerRadiusMm,
            OuterRadiusMm = last.OuterRadiusMm,
            UpdatedAt = DateTimeOffset.Now,
            Photos = [.. history.Take(history.Count - 1)],
        };
        Save(updated);
        return updated;
    }

    /// <summary>Starts the calibration of this batch again from its first disc. Nothing is burned.</summary>
    public CdCalibrationEntry Restart(CdCalibrationEntry entry)
    {
        CdCalibrationStart start = StartOf(entry);
        CdCalibrationEntry updated = entry with
        {
            Status = CdCalibrationStatus.InProgress,
            Round = start.Round,
            InnerRadiusMm = start.InnerRadiusMm,
            OuterRadiusMm = start.OuterRadiusMm,
            UpdatedAt = DateTimeOffset.Now,
            Start = start,
            Photos = [],
        };
        Save(updated);
        return updated;
    }

    /// <summary>The test disc for a record, or a Spanish explanation of why it cannot be drawn.</summary>
    public static ICdCalibrationDisc CreateDisc(CdRulerRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            return new CdSpiralPlan(record);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                $"Con estas medidas la pista del disco iría de {Mm(record.InnerRadiusMm)} a {Mm(record.OuterRadiusMm)} mm "
                + "del centro, y así no se puede armar el disco de prueba. Deshacé la última foto y medí otra.", exception);
        }
    }

    private static string Mm(double value) => value.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');

    public void Save(CdCalibrationEntry entry)
    {
        _entries[entry.Key] = entry;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_entries.Values.OrderBy(e => e.Key).ToArray(), JsonOptions));
        File.Move(temporary, _path, overwrite: true);
    }

    private static IEnumerable<CdCalibrationEntry> Load(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<CdCalibrationEntry[]>(File.ReadAllText(path), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            // Keep the unreadable file for inspection and start empty rather than lose new work.
            File.Copy(path, path + ".danado", overwrite: true);
            return [];
        }
    }
}
