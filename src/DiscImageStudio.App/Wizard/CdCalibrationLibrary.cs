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
    /// <summary>A ruler round is pending; <see cref="CdCalibrationEntry.Round"/> is the next disc to burn.</summary>
    InProgress,
    Done,
}

/// <summary>Where a batch calibration started: the round and geometry of its first test disc.</summary>
public sealed record CdCalibrationStart(int Round, double InnerRadiusMm, double OuterRadiusMm);

/// <summary>
/// One test disc that was read: the round and geometry it was drawn with (enough to rebuild it exactly) and
/// what the user saw on each zone. Keeping it lets a mistyped number be corrected later against the very
/// disc it came from, without burning another one.
/// </summary>
public sealed record CdCalibrationReading(
    int Round,
    double InnerRadiusMm,
    double OuterRadiusMm,
    double InnerRing,
    int InnerSector,
    double OuterRing,
    int OuterSector,
    DateTimeOffset At)
{
    [JsonIgnore] public CdRulerChoice Inner => new(InnerRing, InnerSector);

    [JsonIgnore] public CdRulerChoice Outer => new(OuterRing, OuterSector);

    /// <summary>"Ronda 2: anillo 25 (adentro), anillo 22 (afuera)", as the user typed it.</summary>
    public string Describe()
    {
        if (Round == CdLinePlan.LineRound)
            return $"Ronda {Round}: línea {Number(InnerRing)} (adentro), línea {Number(OuterRing)} (afuera)";
        bool sectors = CdRulerRoundSpec.ForRound(Round).SectorsPerRing > 1;
        return sectors
            ? $"Ronda {Round}: anillo {Number(InnerRing)} sector {InnerSector} (adentro), anillo {Number(OuterRing)} sector {OuterSector} (afuera)"
            : $"Ronda {Round}: anillo {Number(InnerRing)} (adentro), anillo {Number(OuterRing)} (afuera)";
    }

    private static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture).Replace('.', ',');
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
    bool NeedsNewDisc = false)
{
    public string AtipKey => $"{(IsRewritable ? "CD-RW" : "CD-R")} {LeadInTime} {LeadOutTime}";

    public int TotalRounds => CdCalibrationDiscs.LastRound;

    public CdRulerRecord RulerRecord => new(Round, InnerRadiusMm, OuterRadiusMm, Sectors, Math.Max(1, Sectors - 2));

    public CdDiscParameters DiscParameters => new(InnerRadiusMm, OuterRadiusMm, Sectors,
        ImageOuterRadiusMm: CdDiscParameters.StandardImageOuterRadiusMm, UsableSectors: Math.Max(1, Sectors - 2));

    /// <summary>Discs read so far, oldest first. Empty for calibrations saved before readings were kept.</summary>
    [JsonIgnore] public IReadOnlyList<CdCalibrationReading> History => Readings ?? [];
}

/// <summary>A measured geometry that lets a known factory skip the first ruler rounds.</summary>
public sealed record CdKnownStart(string LeadInTime, string Factory, int Round, double InnerRadiusMm, double OuterRadiusMm);

/// <summary>
/// Calibrations per disc batch (ATIP + ring code), stored in the user's profile. A new ring code
/// starts at round 3 from a calibrated batch with the same ATIP, or from a measured preset of the
/// factory; otherwise at round 1. Round 4 (straight lines) finishes every calibration.
/// Every reading is kept with the geometry of the disc it came from, so a wrong number can be corrected
/// (<see cref="UndoLastReading"/>) or all readings typed again from the first disc
/// (<see cref="RestartReadings"/>) without burning new discs.
/// </summary>
public sealed class CdCalibrationLibrary
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Geometry of the first ruler disc of an unknown batch.</summary>
    public const double DefaultInnerRadiusMm = 24.9, DefaultOuterRadiusMm = 57.8;

    /// <summary>
    /// Where the track of the 80 min CD-Rs measured by the project ends (built-in presets, 57.93 to 58.28 mm)
    /// and starts (24.84 to 25.28 mm), with some room. A reading outside is possible but worth a second look.
    /// </summary>
    private const double UsualInnerMin = 24.5, UsualInnerMax = 25.6, UsualOuterMin = 57.5, UsualOuterMax = 58.7;

    /// <summary>
    /// From the built-in measured presets whose ATIP lead-in is recorded (verbatim-cd-r-cmc-97-26-66
    /// and verbatim-cd-r-cmc-43437, two CMC batches 3 µm apart). Round 3 covers ±0.012 mm.
    /// </summary>
    internal static readonly IReadOnlyList<CdKnownStart> KnownStarts =
    [
        new("97m26s66f", "CMC Magnetics", 3, 25.278285, 58.283968),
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

    public CdCalibrationEntry? Find(CdMediaIdentity identity) =>
        _entries.TryGetValue(identity.Key, out CdCalibrationEntry? entry) ? entry : null;

    /// <summary>
    /// The saved entry, or a new one starting at the best known round for this batch: round 3 from the
    /// latest calibrated batch with the same ATIP (other stamper, same factory: a few µm apart), round 3
    /// from a measured preset of the factory, or round 1.
    /// </summary>
    public CdCalibrationEntry FindOrStart(CdMediaIdentity identity)
    {
        if (!identity.HasRingCode)
            throw new ArgumentException("Falta el código del anillo central del disco.", nameof(identity));
        if (Find(identity) is { } existing) return existing;
        (CdCalibrationStart start, string note) = StartFor(identity.AtipKey, identity.LeadInTime, identity.Sectors, except: null);
        return new CdCalibrationEntry(identity.Key, identity.LeadInTime, identity.LeadOutTime, identity.Sectors,
            identity.IsRewritable, CdCalibrationStatus.InProgress, start.Round, start.InnerRadiusMm, start.OuterRadiusMm,
            DateTimeOffset.Now, note, identity.RingCode, start);
    }

    /// <summary>
    /// Where the entry started. Saved since readings are kept; for older entries it is rebuilt the way
    /// <see cref="FindOrStart"/> chose it (an empty note means the default round 1).
    /// </summary>
    public CdCalibrationStart StartOf(CdCalibrationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Start is { } start) return start;
        if (entry.Note.Length == 0) return new(1, DefaultInnerRadiusMm, DefaultOuterRadiusMm);
        return StartFor(entry.AtipKey, entry.LeadInTime, entry.Sectors, except: entry.Key).Start;
    }

    private (CdCalibrationStart Start, string Note) StartFor(string atipKey, string leadInTime, long sectors, string? except)
    {
        CdCalibrationEntry? sibling = _entries.Values
            .Where(entry => entry.Key != except && entry.Status == CdCalibrationStatus.Done && entry.AtipKey == atipKey
                && entry.Sectors == sectors)
            .MaxBy(entry => entry.UpdatedAt);
        if (sibling is not null)
            return (new(3, sibling.InnerRadiusMm, sibling.OuterRadiusMm),
                $"Punto de partida: el lote ya calibrado «{sibling.RingCode}» (mismo código de fábrica)");
        CdKnownStart? known = KnownStarts.FirstOrDefault(start => start.LeadInTime == leadInTime);
        return known is not null
            ? (new(known.Round, known.InnerRadiusMm, known.OuterRadiusMm), $"Punto de partida: preset medido de {known.Factory}")
            : (new(1, DefaultInnerRadiusMm, DefaultOuterRadiusMm), string.Empty);
    }

    /// <summary>
    /// Applies the user's reading of a burned calibration disc: rings (and sectors) for rounds 1 to 3,
    /// the straight line of each band for round 4, after which the batch is calibrated. The reading is
    /// refused, and nothing saved, when it cannot lead to a disc that can be drawn.
    /// </summary>
    public CdCalibrationEntry ApplyRound(CdCalibrationEntry entry, CdRulerChoice inner, CdRulerChoice outer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(outer);
        CdRulerRecord next;
        if (entry.Round == CdLinePlan.LineRound)
        {
            RequireLine(inner.Ring, "de adentro");
            RequireLine(outer.Ring, "de afuera");
            if (CdLinePlan.IsNearEdge(inner.Ring) || CdLinePlan.IsNearEdge(outer.Ring))
                throw new InvalidOperationException(
                    $"La línea elegida está en una punta (1, 2, {CdLinePlan.LinesPerSet - 1} o {CdLinePlan.LinesPerSet}): el disco puede estar "
                    + "más torcido de lo que mide esta ronda. Si escribiste mal algún número de la ronda 3, corregilo con "
                    + "«Corregir el número anterior» (no gasta discos). Si estaba bien, tocá «Grabar otra vez la ronda anterior».");
            CdLinePlan lines = CreateDisc(entry.RulerRecord) as CdLinePlan
                ?? throw new InvalidOperationException("Round 4 must be the straight-line disc.");
            next = Solve(() => lines.Solve(inner.Ring, outer.Ring));
        }
        else
        {
            CdRulerPlan plan = CreateDisc(entry.RulerRecord) as CdRulerPlan
                ?? throw new InvalidOperationException("Rounds 1 to 3 must be ruler discs.");
            RequireCell(plan, inner, "de adentro");
            RequireCell(plan, outer, "de afuera");
            // Round 1 has no previous round to go back to: an edge reading is kept, and the advice is to burn
            // round 1 again centred on it (see AdviceAfter).
            if (entry.Round > 1
                && (plan.IsNearEdge(plan.Spec.InnerZone.Id, inner) || plan.IsNearEdge(plan.Spec.OuterZone.Id, outer)))
                throw new InvalidOperationException(
                    "El anillo elegido está en el borde del rango de esta ronda (uno de los dos primeros o de los dos últimos): "
                    + "el valor real puede estar afuera. Si escribiste mal algún número de la ronda anterior, corregilo con "
                    + "«Corregir el número anterior» (no gasta discos). Si estaba bien, tocá «Grabar otra vez la ronda anterior».");
            next = Solve(() => plan.Solve(inner, outer));
        }
        bool done = entry.Round >= CdLinePlan.LineRound;
        if (!done) _ = CreateDisc(next);
        CdCalibrationReading reading = new(entry.Round, entry.InnerRadiusMm, entry.OuterRadiusMm,
            inner.Ring, inner.Sector, outer.Ring, outer.Sector, DateTimeOffset.Now);
        CdCalibrationEntry updated = entry with
        {
            Status = done ? CdCalibrationStatus.Done : CdCalibrationStatus.InProgress,
            Round = done ? CdLinePlan.LineRound : next.Round,
            InnerRadiusMm = next.InnerRadiusMm,
            OuterRadiusMm = next.OuterRadiusMm,
            UpdatedAt = reading.At,
            Readings = [.. entry.History, reading],
            NeedsNewDisc = false,
        };
        Save(updated);
        return updated;
    }

    /// <summary>
    /// Takes back the last reading: the entry returns to the round and geometry of the disc it came from, so
    /// the user types that disc's numbers again. Nothing is burned. A disc burned after that reading was drawn
    /// from it and no longer applies.
    /// </summary>
    public CdCalibrationEntry UndoLastReading(CdCalibrationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        IReadOnlyList<CdCalibrationReading> history = entry.History;
        if (history.Count == 0)
            throw new InvalidOperationException(
                "No hay números guardados para corregir. Si los cargaste con una versión anterior del programa, "
                + "usá «Volver a escribir todo desde la primera ronda».");
        CdCalibrationReading last = history[^1];
        CdCalibrationEntry updated = entry with
        {
            Status = CdCalibrationStatus.InProgress,
            Round = last.Round,
            InnerRadiusMm = last.InnerRadiusMm,
            OuterRadiusMm = last.OuterRadiusMm,
            UpdatedAt = DateTimeOffset.Now,
            Readings = [.. history.Take(history.Count - 1)],
            NeedsNewDisc = false,
        };
        Save(updated);
        return updated;
    }

    /// <summary>
    /// Goes back to the first disc of the calibration without burning: the user types again, in order, the
    /// numbers of the discs already burned. Each disc was drawn from the numbers of the one before, so they
    /// only stay valid if the same numbers are typed.
    /// </summary>
    public CdCalibrationEntry RestartReadings(CdCalibrationEntry entry)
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
            Readings = [],
            NeedsNewDisc = false,
        };
        Save(updated);
        return updated;
    }

    /// <summary>True when there is something to go back to: readings, or a round past the start.</summary>
    public bool CanRestart(CdCalibrationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        CdCalibrationStart start = StartOf(entry);
        return entry.History.Count > 0 || entry.Round != start.Round || entry.Status == CdCalibrationStatus.Done
            || entry.InnerRadiusMm != start.InnerRadiusMm || entry.OuterRadiusMm != start.OuterRadiusMm;
    }

    /// <summary>
    /// Goes back one round to burn a new disc of it, centred on the current geometry, e.g. when no ring looked
    /// crisp or no line looked straight. The old disc of that round no longer applies: its numbers are not
    /// taken until a new disc is burned or exported (<see cref="CdCalibrationEntry.NeedsNewDisc"/>).
    /// </summary>
    public CdCalibrationEntry RepeatPreviousRound(CdCalibrationEntry entry)
    {
        CdCalibrationEntry updated = entry with
        {
            Status = CdCalibrationStatus.InProgress,
            Round = Math.Max(1, entry.Round - 1),
            UpdatedAt = DateTimeOffset.Now,
            NeedsNewDisc = true,
        };
        Save(updated);
        return updated;
    }

    /// <summary>The disc of the current round was burned or exported again.</summary>
    public CdCalibrationEntry MarkNewDiscReady(CdCalibrationEntry entry)
    {
        if (!entry.NeedsNewDisc) return entry;
        CdCalibrationEntry updated = entry with { NeedsNewDisc = false, UpdatedAt = DateTimeOffset.Now };
        Save(updated);
        return updated;
    }

    /// <summary>
    /// Advice after a reading that was accepted but deserves a second look: a round 1 answer at the edge of
    /// its range, or a geometry unlike the 80 min CD-Rs measured so far. Null when all looks normal.
    /// </summary>
    public static string? AdviceAfter(CdCalibrationEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Status != CdCalibrationStatus.InProgress || entry.History.Count == 0) return null;
        CdCalibrationReading last = entry.History[^1];
        if (last.Round == 1)
        {
            CdRulerPlan plan = new(new CdRulerRecord(1, last.InnerRadiusMm, last.OuterRadiusMm, entry.Sectors,
                Math.Max(1, entry.Sectors - 2)));
            if (plan.IsNearEdge(plan.Spec.InnerZone.Id, last.Inner) || plan.IsNearEdge(plan.Spec.OuterZone.Id, last.Outer))
                return "Ojo: el anillo que elegiste en la ronda 1 está en una punta, así que el valor real puede estar un poco más allá. "
                    + "Conviene grabar la ronda 1 otra vez, centrada en este número: tocá «Grabar otra vez la ronda anterior». "
                    + "Si en la ronda 2 encontrás un anillo nítido en el medio, también podés seguir.";
        }
        if (last.Round <= 2 && (entry.InnerRadiusMm is < UsualInnerMin or > UsualInnerMax
            || entry.OuterRadiusMm is < UsualOuterMin or > UsualOuterMax))
            return $"Ojo: con estos números la pista va de {Mm(entry.InnerRadiusMm)} a {Mm(entry.OuterRadiusMm)} mm del centro, "
                + "y los CD-R de 80 min medidos hasta ahora van de unos 24,8–25,3 a 57,9–58,3 mm. Puede ser tu disco, "
                + "pero revisá que contaste desde adentro (1 = el más cercano al agujero). Si te equivocaste, tocá "
                + "«Corregir el número anterior» (no gasta discos).";
        return null;
    }

    /// <summary>The test disc for a record, or a Spanish explanation of why it cannot be drawn.</summary>
    public static ICdCalibrationDisc CreateDisc(CdRulerRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            return CdCalibrationDiscs.Create(record);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                $"Con estos números la pista del disco iría de {Mm(record.InnerRadiusMm)} a {Mm(record.OuterRadiusMm)} mm "
                + $"del centro, y así no se puede armar el disco de la ronda {record.Round}. Revisá los números: se cuenta "
                + "desde adentro (1 = el más cercano al agujero). Para cambiar un número ya cargado usá «Corregir el número "
                + "anterior» o «Volver a escribir todo desde la primera ronda» (ninguno gasta discos).", exception);
        }
    }

    private static CdRulerRecord Solve(Func<CdRulerRecord> solve)
    {
        try
        {
            return solve();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            throw new InvalidOperationException(
                "Esos números no corresponden a un disco posible. Revisá que sean de este disco y que contaste desde adentro "
                + "(1 = el más cercano al agujero).", exception);
        }
    }

    private static void RequireLine(double line, string zone)
    {
        if (!(line >= 1 && line <= CdLinePlan.LinesPerSet))
            throw new FormatException($"En la zona {zone} las líneas van de 1 a {CdLinePlan.LinesPerSet}.");
    }

    private static void RequireCell(CdRulerPlan plan, CdRulerChoice choice, string zone)
    {
        int rings = plan.Spec.RingsPerZone, sectors = plan.Spec.SectorsPerRing;
        if (!(choice.Ring >= 1 && choice.Ring <= rings))
            throw new FormatException($"En la ronda {plan.Spec.Round} los anillos de la zona {zone} van de 1 a {rings}.");
        if (choice.Sector < 1 || choice.Sector > sectors)
            throw new FormatException(sectors == 1
                ? $"En la ronda {plan.Spec.Round} no hay sectores: dejá el sector en 1."
                : $"En la ronda {plan.Spec.Round} los sectores van de 1 a {sectors}.");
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
