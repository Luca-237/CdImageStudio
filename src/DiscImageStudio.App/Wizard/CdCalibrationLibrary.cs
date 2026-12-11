using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    string RingCode = "")
{
    public string AtipKey => $"{(IsRewritable ? "CD-RW" : "CD-R")} {LeadInTime} {LeadOutTime}";

    public int TotalRounds => CdCalibrationDiscs.LastRound;

    public CdRulerRecord RulerRecord => new(Round, InnerRadiusMm, OuterRadiusMm, Sectors, Math.Max(1, Sectors - 2));

    public CdDiscParameters DiscParameters => new(InnerRadiusMm, OuterRadiusMm, Sectors,
        ImageOuterRadiusMm: CdDiscParameters.StandardImageOuterRadiusMm, UsableSectors: Math.Max(1, Sectors - 2));
}

/// <summary>A measured geometry that lets a known factory skip the first ruler rounds.</summary>
public sealed record CdKnownStart(string LeadInTime, string Factory, int Round, double InnerRadiusMm, double OuterRadiusMm);

/// <summary>
/// Calibrations per disc batch (ATIP + ring code), stored in the user's profile. A new ring code
/// starts at round 3 from a calibrated batch with the same ATIP, or from a measured preset of the
/// factory; otherwise at round 1. Round 4 (straight lines) finishes every calibration.
/// </summary>
public sealed class CdCalibrationLibrary
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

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
        CdCalibrationEntry? sibling = _entries.Values
            .Where(entry => entry.Status == CdCalibrationStatus.Done && entry.AtipKey == identity.AtipKey
                && entry.Sectors == identity.Sectors)
            .MaxBy(entry => entry.UpdatedAt);
        CdKnownStart? known = KnownStarts.FirstOrDefault(start => start.LeadInTime == identity.LeadInTime);
        (int round, double inner, double outer, string note) = sibling is not null
            ? (3, sibling.InnerRadiusMm, sibling.OuterRadiusMm, $"Punto de partida: el lote ya calibrado «{sibling.RingCode}» (mismo código de fábrica)")
            : known is not null
                ? (known.Round, known.InnerRadiusMm, known.OuterRadiusMm, $"Punto de partida: preset medido de {known.Factory}")
                : (1, 24.9, 57.8, string.Empty);
        return new CdCalibrationEntry(identity.Key, identity.LeadInTime, identity.LeadOutTime, identity.Sectors,
            identity.IsRewritable, CdCalibrationStatus.InProgress, round, inner, outer, DateTimeOffset.Now, note,
            identity.RingCode);
    }

    /// <summary>
    /// Applies the user's reading of a burned calibration disc: rings (and sectors) for rounds 1 to 3,
    /// the straight line of each band for round 4, after which the batch is calibrated.
    /// </summary>
    public CdCalibrationEntry ApplyRound(CdCalibrationEntry entry, CdRulerChoice inner, CdRulerChoice outer)
    {
        CdRulerRecord next;
        if (entry.Round == CdLinePlan.LineRound)
        {
            if (CdLinePlan.IsNearEdge(inner.Ring) || CdLinePlan.IsNearEdge(outer.Ring))
                throw new InvalidOperationException(
                    "La línea elegida está en una punta del rango: el disco puede estar más torcido de lo que cubre "
                    + "esta ronda. Repetí la ronda 3 en vez de seguir.");
            next = new CdLinePlan(entry.RulerRecord).Solve(inner.Ring, outer.Ring);
        }
        else
        {
            CdRulerPlan plan = new(entry.RulerRecord);
            if (plan.IsNearEdge(plan.Spec.InnerZone.Id, inner) || plan.IsNearEdge(plan.Spec.OuterZone.Id, outer))
                throw new InvalidOperationException(
                    "El anillo elegido está en el borde del rango de esta ronda: el valor real puede estar afuera. "
                    + "Repetí la ronda anterior en vez de seguir.");
            next = plan.Solve(inner, outer);
        }
        bool done = entry.Round >= CdLinePlan.LineRound;
        CdCalibrationEntry updated = entry with
        {
            Status = done ? CdCalibrationStatus.Done : CdCalibrationStatus.InProgress,
            Round = done ? CdLinePlan.LineRound : next.Round,
            InnerRadiusMm = next.InnerRadiusMm,
            OuterRadiusMm = next.OuterRadiusMm,
            UpdatedAt = DateTimeOffset.Now,
        };
        Save(updated);
        return updated;
    }

    /// <summary>Goes back one round, e.g. when no ring looked crisp or no line looked straight.</summary>
    public CdCalibrationEntry RepeatPreviousRound(CdCalibrationEntry entry)
    {
        CdCalibrationEntry updated = entry with
        {
            Status = CdCalibrationStatus.InProgress,
            Round = Math.Max(1, entry.Round - 1),
            UpdatedAt = DateTimeOffset.Now,
        };
        Save(updated);
        return updated;
    }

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
