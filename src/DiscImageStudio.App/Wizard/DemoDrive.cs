using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiscImageStudio.Burning;

namespace DiscImageStudio.Wizard;

/// <summary>
/// Burner and disc of the demo: always a blank CD-R 80 min in the tray, and "burning" produces the whole disc
/// (the real generator runs) into nowhere, with real progress. Nothing touches a drive.
/// </summary>
internal sealed class DemoDrive : IOpticalDriveProbe, IOpticalDiscBurner
{
    /// <summary>Geometry of the simulated disc; the demo calibration has to find it from the example photos.</summary>
    public const double TrueInnerRadiusMm = 25.0731, TrueOuterRadiusMm = 57.9468;

    public static readonly CdAtipInfo Atip = new("97m15s17f", "79m59s74f", 359849, false);

    private static readonly OpticalDriveInfo Drive = new("demo-drive", "CD Studio", "Grabadora de demostración", "1.0", ["D:\\"]);

    /// <summary>Where the demo keeps its calibrations, apart from the real ones.</summary>
    public static string LibraryPath => Path.Combine(Path.GetTempPath(), "CdStudio-demo", "cd-calibraciones.json");

    public Task<OpticalDriveProbeResult> ProbeAsync(string? preferredDeviceId = null, CancellationToken cancellationToken = default)
    {
        OpticalDriveMediaInfo media = new(0x09, "CD-R", OpticalDriveMediaFamily.Cd, OpticalDiscState.Blank, false, 0,
            null, null, Atip, Atip.LeadOutSectors, Atip.LeadOutSectors - 2, Atip.LeadOutSectors, 0, [], [1200, 600, 300]);
        return Task.FromResult(new OpticalDriveProbeResult([Drive], Drive, media));
    }

    public Task<IReadOnlyList<OpticalBurnDevice>> GetDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OpticalBurnDevice>>([new(Drive.Id, "Grabadora de demostración", Drive.VolumePaths)]);

    public Task<long> GetMediaSectorCountAsync(string deviceId, OpticalBurnMediaKind mediaKind, CancellationToken cancellationToken = default) =>
        Task.FromResult(Atip.LeadOutSectors);

    public Task<OpticalMediaCapacity> GetMediaCapacityAsync(string deviceId, OpticalBurnMediaKind mediaKind,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new OpticalMediaCapacity(Atip.LeadOutSectors, Atip.LeadOutSectors - 2) { CdAtip = Atip });

    public Task<IReadOnlyList<OpticalWriteSpeed>> GetSupportedWriteSpeedsAsync(string deviceId, OpticalBurnMediaKind mediaKind,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OpticalWriteSpeed>>([new(1200, false), new(600, false), new(300, false)]);

    public Task<OpticalBurnResult> BurnAsync(OpticalBurnRequest request, IProgress<OpticalBurnProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        return Task.Run(() =>
        {
            Stopwatch clock = Stopwatch.StartNew();
            ProgressStream sink = new(request.ContentLength, progress, clock);
            request.ProduceContent(sink, cancellationToken);
            progress?.Report(new OpticalBurnProgress("Listo", "Demostración: no se grabó ningún disco.", request.ContentLength,
                request.ContentLength));
            return new OpticalBurnResult(request.DeviceId, request.MediaKind, request.ContentLength, clock.Elapsed);
        }, cancellationToken);
    }

    /// <summary>Counts what the generator writes and reports it as burn progress.</summary>
    private sealed class ProgressStream(long total, IProgress<OpticalBurnProgress>? progress, Stopwatch clock) : Stream
    {
        private long _written, _reported;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _written += buffer.Length;
            if (_written - _reported < total / 200 && _written < total) return;
            _reported = _written;
            double seconds = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            progress?.Report(new OpticalBurnProgress("Grabando", "Grabando (demostración, sin disco)…", _written, total,
                _written / seconds));
        }
    }
}
