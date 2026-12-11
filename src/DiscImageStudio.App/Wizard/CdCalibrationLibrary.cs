using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DiscImageStudio.Burning;
using DiscImageStudio.Cd;

namespace DiscImageStudio.Wizard;

/// <summary>
/// Identity of a blank CD-R batch as the drive reads it from the pre-groove (ATIP): the
/// lead-in start time is stamped by the dye/factory, the lead-out time fixes the capacity.
/// Discs with the same identity share the same geometry closely enough to share a calibration.
/// </summary>
public sealed record CdMediaIdentity(string LeadInTime, string LeadOutTime, long Sectors, bool IsRewritable)
{
    public string Key => $"{(IsRewritable ? "CD-RW" : "CD-R")} {LeadInTime} {LeadOutTime}";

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
    string Note = "")
{
    public CdRulerRecord RulerRecord => new(Round, InnerRadiusMm, OuterRadiusMm, Sectors, Math.Max(1, Sectors - 2));

    public CdDiscParameters DiscParameters => new(InnerRadiusMm, OuterRadiusMm, Sectors,
        ImageOuterRadiusMm: CdDiscParameters.StandardImageOuterRadiusMm, UsableSectors: Math.Max(1, Sectors - 2));
}

/// <summary>A measured geometry that lets a known factory skip the first ruler rounds.</summary>
public sealed record CdKnownStart(string LeadInTime, string Factory, int Round, double InnerRadiusMm, double OuterRadiusMm);

/// <summary>
/// Calibrations per disc batch, stored in the user's profile. Unknown batches start at ruler
/// round 1; batches from a factory with measured presets start at a later round.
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

    /// <summary>The saved entry, or a new one starting at the best known round for this batch.</summary>
    public CdCalibrationEntry FindOrStart(CdMediaIdentity identity)
    {
        if (Find(identity) is { } existing) return existing;
        CdKnownStart? known = KnownStarts.FirstOrDefault(start => start.LeadInTime == identity.LeadInTime);
        return new CdCalibrationEntry(identity.Key, identity.LeadInTime, identity.LeadOutTime, identity.Sectors,
            identity.IsRewritable, CdCalibrationStatus.InProgress, known?.Round ?? 1,
            known?.InnerRadiusMm ?? 24.9, known?.OuterRadiusMm ?? 57.8, DateTimeOffset.Now,
            known is null ? string.Empty : $"Punto de partida: preset medido de {known.Factory}");
    }

    /// <summary>
    /// Applies the user's reading of a burned ruler disc. After round 3 the batch is calibrated;
    /// a later round 3 can still refine it.
    /// </summary>
    public CdCalibrationEntry ApplyRound(CdCalibrationEntry entry, CdRulerChoice inner, CdRulerChoice outer)
    {
        CdRulerPlan plan = new(entry.RulerRecord);
        if (plan.IsNearEdge(plan.Spec.InnerZone.Id, inner) || plan.IsNearEdge(plan.Spec.OuterZone.Id, outer))
            throw new InvalidOperationException(
                "El anillo elegido está en el borde del rango de esta ronda: el valor real puede estar afuera. "
                + "Repetí la ronda anterior en vez de seguir.");
        CdRulerRecord next = plan.Solve(inner, outer);
        bool done = entry.Round >= 3;
        CdCalibrationEntry updated = entry with
        {
            Status = done ? CdCalibrationStatus.Done : CdCalibrationStatus.InProgress,
            Round = done ? 3 : next.Round,
            InnerRadiusMm = next.InnerRadiusMm,
            OuterRadiusMm = next.OuterRadiusMm,
            UpdatedAt = DateTimeOffset.Now,
        };
        Save(updated);
        return updated;
    }

    /// <summary>Goes back one round, e.g. when no ring looked crisp.</summary>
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
