using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Transport;

public enum MachineDispatchState
{
    Pending,
    Encoding,
    Sending,
    Succeeded,
    Failed,
    Cancelled,
    Skipped
}

public sealed record EndpointConflictGroup(
    string EndpointKey,
    string EndpointDisplay,
    IReadOnlyList<string> ProfileNames);

public sealed record OversizedMachineInfo(
    MachineProfile Profile,
    double CarriageWidthMm,
    double FeedLengthMm,
    string WarningText);

public sealed record MultiCutterPreflightReport(
    IReadOnlyList<EndpointConflictGroup> DuplicateEndpoints,
    IReadOnlyList<MachineProfile> MissingMarkProtocolProfiles,
    IReadOnlyList<OversizedMachineInfo> OversizedProfiles,
    IReadOnlyList<MachineProfile> StrictlyReadyProfiles,
    IReadOnlyList<MachineProfile> ProtocolReadyProfiles)
{
    public bool HasDuplicateEndpoints => DuplicateEndpoints.Count > 0;
    public bool HasMissingMarkProtocols => MissingMarkProtocolProfiles.Count > 0;
    public bool HasOversizedProfiles => OversizedProfiles.Count > 0;
}

public sealed record MachineDispatchProgress(
    MachineProfile Profile,
    MachineDispatchState State,
    string StatusText,
    int BytesSent = 0);

public sealed record MachineDispatchItemResult(
    MachineProfile Profile,
    MachineDispatchState State,
    int BytesSent,
    string Message,
    TimeSpan Elapsed);

public sealed record MultiCutterBatchResult(
    IReadOnlyList<MachineDispatchItemResult> Items,
    int SucceededCount,
    int FailedCount,
    int CancelledCount,
    bool BlockedByDuplicateEndpoints,
    string SummaryMessage);

/// <summary>
/// Fleet dispatch orchestrator for multi-cutter print shops (1 to 50+ cutters across mixed protocols &amp; coordinate systems):
/// - Validates duplicate physical endpoints (IP:Port, COMx, RAW Printer) so two parallel streams never collide on one device.
/// - Checks per-machine registration mark protocol support and 2D cutting bounds (MaxCarriageWidthMm &amp; MaxFeedLengthMm).
/// - Encodes each cutter's exact protocol, coordinate system, UnitsPerMm, PortraitFeedMode, and byte cipher independently.
/// - Dispatches in parallel with bounded concurrency (default 8 simultaneous LAN connections) and per-port locks.
/// </summary>
public sealed class MultiCutterDispatchService
{
    private readonly ProfileCommandGenerator _generator;
    private readonly Func<string?, ICutterTransport> _transportFactory;

    public MultiCutterDispatchService(
        ProfileCommandGenerator? generator = null,
        Func<string?, ICutterTransport>? transportFactory = null)
    {
        _generator = generator ?? new ProfileCommandGenerator();
        _transportFactory = transportFactory ?? CutterTransportFactory.Create;
    }

    public MultiCutterPreflightReport ValidateSelection(
        CutJob job,
        IReadOnlyList<MachineProfile> selectedProfiles,
        CutOrderOptions? cutOrderOptions)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(selectedProfiles);

        int extraCwDeg = cutOrderOptions?.FeedRotationCwDegrees ?? 0;
        var markType = job.RegistrationMarks.Type;

        // 1. Detect duplicate physical endpoints among selected profiles
        var byEndpoint = new Dictionary<string, (string Display, List<string> Names)>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in selectedProfiles)
        {
            string key = profile.GetNormalizedEndpointKey();
            if (!byEndpoint.TryGetValue(key, out var group))
            {
                group = (profile.EndpointDisplayText, new List<string>());
                byEndpoint[key] = group;
            }
            group.Names.Add(profile.ProfileName);
        }

        var conflicts = byEndpoint
            .Where(kv => kv.Value.Names.Count > 1)
            .Select(kv => new EndpointConflictGroup(kv.Key, kv.Value.Display, kv.Value.Names))
            .ToList();

        // 2. Check mark protocol compatibility & 2D machine cutting limits per profile
        var missingMark = new List<MachineProfile>();
        var oversized = new List<OversizedMachineInfo>();
        var strictlyReady = new List<MachineProfile>();
        var protocolReady = new List<MachineProfile>();

        foreach (var profile in selectedProfiles)
        {
            if (!profile.HasProtocolForMarkType(markType))
            {
                missingMark.Add(profile);
                continue;
            }

            protocolReady.Add(profile);

            var machinePaper = ProfileCommandGenerator.TransformPaperForMachineFeed(
                job.Paper, profile.PortraitFeedMode, extraCwDeg);
            var (overW, overL, carriageW, feedL, warning) = profile.EvaluateMachineSheetLimits(machinePaper);

            if (overW || overL)
                oversized.Add(new OversizedMachineInfo(profile, carriageW, feedL, warning));
            else
                strictlyReady.Add(profile);
        }

        return new MultiCutterPreflightReport(conflicts, missingMark, oversized, strictlyReady, protocolReady);
    }

    public async Task<MultiCutterBatchResult> DispatchBatchAsync(
        CutJob job,
        IReadOnlyList<MachineProfile> targetProfiles,
        CutOrderOptions? cutOrderOptions,
        Action<MachineDispatchProgress>? onMachineProgress = null,
        int maxConcurrency = 8,
        int responseWaitMs = 700,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(targetProfiles);

        if (targetProfiles.Count == 0)
        {
            return new MultiCutterBatchResult(
                Array.Empty<MachineDispatchItemResult>(),
                0, 0, 0, false,
                "Chưa có máy cắt hợp lệ nào để gửi lệnh.");
        }

        // Hard safety guard: never send simultaneous streams to duplicate physical endpoints!
        var preflight = ValidateSelection(job, targetProfiles, cutOrderOptions);
        if (preflight.HasDuplicateEndpoints)
        {
            var first = preflight.DuplicateEndpoints[0];
            string msg = $"Chặn gửi an toàn: Các máy [{string.Join(", ", first.ProfileNames)}] đang dùng trùng địa chỉ kết nối ({first.EndpointDisplay}).";
            return new MultiCutterBatchResult(
                Array.Empty<MachineDispatchItemResult>(),
                0, 0, 0,
                BlockedByDuplicateEndpoints: true,
                SummaryMessage: msg);
        }

        int boundedConcurrency = Math.Clamp(maxConcurrency, 1, 32);
        using var semaphore = new SemaphoreSlim(boundedConcurrency, boundedConcurrency);
        var endpointLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        // Structural encoding cache: machines sharing identical protocol & coordinate reference share encoded bytes without re-optimizing,
        // while mixed fleets (e.g. K8 Pro + B13 Plus) each get their exact machine-specific payload!
        var payloadCache = new ConcurrentDictionary<string, Lazy<GeneratedCutPayload>>(StringComparer.Ordinal);
        var results = new MachineDispatchItemResult[targetProfiles.Count];

        var tasks = new Task[targetProfiles.Count];
        for (int idx = 0; idx < targetProfiles.Count; idx++)
        {
            int slot = idx;
            var profile = targetProfiles[slot];

            tasks[slot] = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                if (cancellationToken.IsCancellationRequested)
                {
                    onMachineProgress?.Invoke(new MachineDispatchProgress(profile, MachineDispatchState.Cancelled, "Đã hủy"));
                    results[slot] = new MachineDispatchItemResult(profile, MachineDispatchState.Cancelled, 0, "Đã hủy trước khi gửi.", TimeSpan.Zero);
                    return;
                }

                bool enteredGlobal = false;
                SemaphoreSlim? portGate = null;
                bool enteredPort = false;

                try
                {
                    await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    enteredGlobal = true;

                    portGate = endpointLocks.GetOrAdd(profile.GetNormalizedEndpointKey(), _ => new SemaphoreSlim(1, 1));
                    await portGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    enteredPort = true;

                    onMachineProgress?.Invoke(new MachineDispatchProgress(profile, MachineDispatchState.Encoding, "Đang mã hóa theo Profile..."));

                    string sig = BuildEncodingSignature(profile, job.RegistrationMarks.Type, cutOrderOptions);
                    var payload = payloadCache.GetOrAdd(
                        sig,
                        _ => new Lazy<GeneratedCutPayload>(
                            () => _generator.Generate(job, profile, cutOrderOptions),
                            LazyThreadSafetyMode.ExecutionAndPublication)).Value;

                    onMachineProgress?.Invoke(new MachineDispatchProgress(
                        profile,
                        MachineDispatchState.Sending,
                        $"Đang gửi ({profile.EndpointDisplayText})...",
                        payload.RawBytes.Length));

                    var transport = _transportFactory(profile.Connection.Type);
                    var sendRes = await transport.SendRawAsync(
                        profile.Connection,
                        payload.RawBytes,
                        responseWaitMs: targetProfiles.Count > 1 ? Math.Min(responseWaitMs, 600) : responseWaitMs,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    sw.Stop();
                    if (sendRes.Success)
                    {
                        string okMsg = $"✓ Đã gửi ({sendRes.BytesSent:N0} B · {sw.ElapsedMilliseconds} ms)";
                        onMachineProgress?.Invoke(new MachineDispatchProgress(profile, MachineDispatchState.Succeeded, okMsg, sendRes.BytesSent));
                        results[slot] = new MachineDispatchItemResult(profile, MachineDispatchState.Succeeded, sendRes.BytesSent, sendRes.Message, sw.Elapsed);
                    }
                    else
                    {
                        string errMsg = $"✕ {sendRes.Message}";
                        onMachineProgress?.Invoke(new MachineDispatchProgress(profile, MachineDispatchState.Failed, errMsg));
                        results[slot] = new MachineDispatchItemResult(profile, MachineDispatchState.Failed, 0, sendRes.Message, sw.Elapsed);
                    }
                }
                catch (OperationCanceledException)
                {
                    sw.Stop();
                    onMachineProgress?.Invoke(new MachineDispatchProgress(profile, MachineDispatchState.Cancelled, "Đã dừng gửi"));
                    results[slot] = new MachineDispatchItemResult(profile, MachineDispatchState.Cancelled, 0, "Đã dừng gửi theo yêu cầu.", sw.Elapsed);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    string err = $"✕ Lỗi: {ex.Message}";
                    onMachineProgress?.Invoke(new MachineDispatchProgress(profile, MachineDispatchState.Failed, err));
                    results[slot] = new MachineDispatchItemResult(profile, MachineDispatchState.Failed, 0, ex.Message, sw.Elapsed);
                }
                finally
                {
                    if (enteredPort && portGate != null)
                        portGate.Release();
                    if (enteredGlobal)
                        semaphore.Release();
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var gate in endpointLocks.Values)
            gate.Dispose();

        int okCount = results.Count(r => r.State == MachineDispatchState.Succeeded);
        int failCount = results.Count(r => r.State == MachineDispatchState.Failed);
        int cancelCount = results.Count(r => r.State == MachineDispatchState.Cancelled);

        string summary = failCount == 0 && cancelCount == 0
            ? $"Đã gửi lệnh cắt thành công tới {okCount}/{results.Length} máy cắt."
            : $"Hoàn tất gửi: {okCount}/{results.Length} thành công" +
              (failCount > 0 ? $", {failCount} máy lỗi kết nối" : "") +
              (cancelCount > 0 ? $", {cancelCount} máy đã hủy" : "") + ".";

        return new MultiCutterBatchResult(results, okCount, failCount, cancelCount, false, summary);
    }

    private static string BuildEncodingSignature(MachineProfile profile, RegistrationMarkType markType, CutOrderOptions? opts)
    {
        var proto = profile.GetProtocolForMarkType(markType);
        string protoJson = JsonSerializer.Serialize(proto);
        int rot = opts?.FeedRotationCwDegrees ?? 0;
        return $"{profile.UnitsPerMm:R}|{profile.Origin}|{profile.InvertX}|{profile.InvertY}|{profile.OvercutMm:R}|{profile.PortraitFeedMode}|{rot}|{protoJson}";
    }
}
