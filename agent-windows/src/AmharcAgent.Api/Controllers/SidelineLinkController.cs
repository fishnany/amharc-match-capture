using AmharcAgent.Core.Domain;
using AmharcAgent.Core.Interfaces;
using AmharcAgent.Core.Models;
using AmharcAgent.Data.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace AmharcAgent.Api.Controllers;

/// <summary>
/// Unified Bi-Directional Control &amp; Dual-Clock Link between AMHARC Tagger Pro (v2.7+)
/// and AMHARC Match Capture (v0.2+).
///
/// Establishes Tagger Pro as the single Match Setup, Scoreboard, and Official Match Clock
/// surface while Capture operates as the resilient Windows Hardware Media &amp; Broadcast
/// Sidecar (1-laptop loopback 127.0.0.1:5000 or 2-laptop LAN rig).
/// </summary>
[ApiController]
[Route("api/sideline")]
public class SidelineLinkController(
    IMatchRepository matches,
    IRecordingService recording,
    IMatchClockService clock,
    ICameraAdapter camera,
    IStorageMonitorService storage,
    IOverlayService overlay,
    IAmharcCommandDispatcher commandDispatcher,
    ILogger<SidelineLinkController> logger,
    IBroadcastPresentationPublicationScheduler? broadcastScheduler = null) : ControllerBase
{
    public const string CaptureAgentVersion = "0.2.0";

    [HttpGet("telemetry")]
    public async Task<IActionResult> GetTelemetry(
        [FromQuery] string? matchId = null,
        CancellationToken ct = default)
    {
        var boundMatch = await ResolveBoundMatchAsync(matchId, ct);
        return Ok(BuildTelemetrySnapshot(boundMatch));
    }

    /// <summary>
    /// Idempotently binds a Tagger Pro match onto Capture using the same MatchId
    /// so MKV segments, MP4 clips, and broadcast score-bugs map 1:1 with zero manual double-entry.
    /// </summary>
    [HttpPost("session-bind")]
    public async Task<IActionResult> BindSession(
        [FromBody] SidelineSessionBindRequest req,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.MatchId))
        {
            return BadRequest(new { error = "matchId is required." });
        }

        var cleanId = req.MatchId.Trim();
        if (!IsSafeMatchIdentifier(cleanId))
        {
            return BadRequest(new { error = "Invalid matchId format." });
        }

        if (string.IsNullOrWhiteSpace(req.HomeTeam) || string.IsNullOrWhiteSpace(req.AwayTeam))
        {
            return BadRequest(new { error = "homeTeam and awayTeam are required." });
        }

        var sport = MapSport(req.Code);
        var periodStructure = string.Equals(req.PeriodStructure, "quarters", StringComparison.OrdinalIgnoreCase)
            ? PeriodStructure.FourQuarters
            : PeriodStructure.TwoPeriods;
        var parsedDate = DateOnly.TryParse(req.Date, out var d)
            ? d
            : DateOnly.FromDateTime(DateTime.Today);

        var now = DateTimeOffset.UtcNow;
        var existing = await matches.GetByIdAsync(cleanId, ct);
        Match saved;

        if (existing is null)
        {
            var created = new Match
            {
                MatchId = cleanId,
                Sport = sport,
                Competition = req.Competition?.Trim() ?? "match",
                Season = parsedDate.Year.ToString(),
                HomeTeam = req.HomeTeam.Trim(),
                AwayTeam = req.AwayTeam.Trim(),
                Venue = string.IsNullOrWhiteSpace(req.Venue) ? null : req.Venue.Trim(),
                Date = parsedDate,
                PeriodStructure = periodStructure,
                Status = MatchStatus.Ready,
                CurrentPeriod = 1,
                Notes = "Bound automatically from AMHARC Tagger Pro",
                CreatedAt = now,
                UpdatedAt = now
            };
            saved = await matches.CreateAsync(created, ct);
            logger.LogInformation(
                "Bound new Tagger Pro match {MatchId} ({Home} v {Away})",
                cleanId, saved.HomeTeam, saved.AwayTeam);
        }
        else
        {
            existing.Sport = sport;
            existing.HomeTeam = req.HomeTeam.Trim();
            existing.AwayTeam = req.AwayTeam.Trim();
            if (!string.IsNullOrWhiteSpace(req.Competition))
                existing.Competition = req.Competition.Trim();
            if (!string.IsNullOrWhiteSpace(req.Venue))
                existing.Venue = req.Venue.Trim();
            existing.PeriodStructure = periodStructure;
            existing.Date = parsedDate;
            if (existing.Status == MatchStatus.Setup)
                existing.Status = MatchStatus.Ready;
            existing.UpdatedAt = now;
            saved = await matches.UpdateAsync(existing, ct);
        }

        return Ok(BuildTelemetrySnapshot(saved));
    }

    /// <summary>
    /// Synchronises live scoreboard (G-PP + 2-pt), period, and official match clock from Tagger Pro
    /// into Capture's broadcast overlay &amp; presentation state, returning Capture's exact monotonic
    /// recordingElapsedMs for dual-clock event stamping.
    /// </summary>
    [HttpPost("live-state")]
    public async Task<IActionResult> PushLiveState(
        [FromBody] SidelineLiveStateRequest req,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.MatchId) || !IsSafeMatchIdentifier(req.MatchId.Trim()))
        {
            return BadRequest(new { error = "Valid matchId is required." });
        }

        var cleanId = req.MatchId.Trim();
        var match = await matches.GetByIdAsync(cleanId, ct);
        if (match is null && !string.IsNullOrWhiteSpace(req.HomeTeam) && !string.IsNullOrWhiteSpace(req.AwayTeam))
        {
            match = await matches.CreateAsync(new Match
            {
                MatchId = cleanId,
                Sport = MapSport(req.Code),
                HomeTeam = req.HomeTeam.Trim(),
                AwayTeam = req.AwayTeam.Trim(),
                Competition = "live",
                Season = DateTime.Today.Year.ToString(),
                Status = MatchStatus.Ready,
                CurrentPeriod = Math.Max(1, req.PeriodNumber),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            }, ct);
        }

        if (match is null)
        {
            return NotFound(new { error = $"Match '{cleanId}' is not bound yet." });
        }

        // Ensure at most one operationally live match in SQLite (satisfies GetActiveMatchAsync invariant)
        if (req.ClockRunning)
        {
            var all = await matches.GetAllAsync(ct);
            foreach (var other in all)
            {
                if (other.MatchId != cleanId &&
                    other.Status is MatchStatus.Active or MatchStatus.Paused or MatchStatus.HalfTime or MatchStatus.ExtraTimeInterval)
                {
                    other.Status = MatchStatus.Complete;
                    other.UpdatedAt = DateTimeOffset.UtcNow;
                    await matches.UpdateAsync(other, ct);
                }
            }
        }

        match.HomeGoals = Math.Max(0, req.HomeGoals);
        match.HomeTwoPointScores = ScoringRules.SupportsTwoPointScore(match.Sport)
            ? Math.Max(0, req.HomeTwoPoints)
            : 0;
        match.HomePoints = Math.Max(0, req.HomePoints);
        match.AwayGoals = Math.Max(0, req.AwayGoals);
        match.AwayTwoPointScores = ScoringRules.SupportsTwoPointScore(match.Sport)
            ? Math.Max(0, req.AwayTwoPoints)
            : 0;
        match.AwayPoints = Math.Max(0, req.AwayPoints);
        match.CurrentPeriod = Math.Max(1, req.PeriodNumber);
        match.Status = req.ClockRunning
            ? MatchStatus.Active
            : (match.Status == MatchStatus.Active ? MatchStatus.Paused : match.Status);
        match.UpdatedAt = DateTimeOffset.UtcNow;

        var saved = await matches.UpdateAsync(match, ct);

        // Synchronise subject-bound canonical match clock so BroadcastPresentationStateV1
        // never throws CLOCK_SUBJECT_REFUSAL and SignalR / broadcast overlays stay live.
        SynchronizeSubjectClock(
            saved.MatchId,
            saved.CurrentPeriod,
            Math.Max(0, req.ClockSeconds),
            req.ClockRunning);

        // Drive live broadcast overlay (total over-the-bar points = 2pt*2 + 1pt)
        var homeDisplayPts = (saved.HomeTwoPointScores * 2) + saved.HomePoints;
        var awayDisplayPts = (saved.AwayTwoPointScores * 2) + saved.AwayPoints;
        if (string.IsNullOrWhiteSpace(overlay.State.ActiveTemplateId))
        {
            overlay.SetTemplate("standard-scoreboard");
        }
        if (!overlay.State.IsVisible)
        {
            overlay.ShowScoreboard();
        }
        overlay.UpdateScore(saved.HomeGoals, homeDisplayPts, saved.AwayGoals, awayDisplayPts);
        overlay.UpdateClock(Math.Max(0, req.ClockSeconds), saved.CurrentPeriod);
        broadcastScheduler?.RequestPublication(saved.MatchId);

        return Ok(BuildTelemetrySnapshot(saved));
    }

    private void SynchronizeSubjectClock(
        string matchId,
        int periodNumber,
        int targetClockSeconds,
        bool shouldRun)
    {
        try
        {
            if (clock is ISubjectBoundClockService subjectClock)
            {
                ClockState current;
                try
                {
                    current = subjectClock.ReadFor(matchId, s => s);
                }
                catch (InvalidOperationException)
                {
                    clock.Reset();
                    subjectClock.StartFor(matchId);
                    current = subjectClock.ReadFor(matchId, s => s);
                }

                subjectClock.ApplyFor(matchId, () =>
                {
                    if (current.CurrentPeriod != periodNumber)
                    {
                        clock.StartPeriod(periodNumber);
                    }
                    if (shouldRun && !clock.State.IsRunning)
                    {
                        clock.Resume();
                    }
                    else if (!shouldRun && clock.State.IsRunning)
                    {
                        clock.Pause();
                    }
                    if (Math.Abs(clock.State.MatchClockSeconds - targetClockSeconds) >= 1)
                    {
                        clock.Correct(targetClockSeconds, "Tagger Pro live sync");
                    }
                });
            }
            else
            {
                if (clock.State.CurrentPeriod != periodNumber)
                    clock.StartPeriod(periodNumber);
                if (shouldRun && !clock.State.IsRunning)
                    clock.Resume();
                else if (!shouldRun && clock.State.IsRunning)
                    clock.Pause();
                if (Math.Abs(clock.State.MatchClockSeconds - targetClockSeconds) >= 1)
                    clock.Correct(targetClockSeconds, "Tagger Pro live sync");
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Non-fatal clock sync warning for match {MatchId}", matchId);
        }
    }

    /// <summary>
    /// Allows Tagger Pro's Master/Lead station to start or stop Capture MKV recording remotely.
    /// </summary>
    [HttpPost("recording")]
    public async Task<IActionResult> ControlRecording(
        [FromBody] SidelineRecordingControlRequest req,
        CancellationToken ct = default)
    {
        var action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is not ("start" or "stop"))
        {
            return BadRequest(new { error = "action must be 'start' or 'stop'." });
        }

        try
        {
            if (action == "start")
            {
                if (string.IsNullOrWhiteSpace(req.MatchId) || !IsSafeMatchIdentifier(req.MatchId.Trim()))
                {
                    return BadRequest(new { error = "Valid matchId is required to start recording." });
                }

                var cleanId = req.MatchId.Trim();
                if (recording.State != RecordingState.Recording)
                {
                    var parameters = new Dictionary<string, string?>
                    {
                        ["cameraId"] = string.IsNullOrWhiteSpace(req.CameraId) ? "primary" : req.CameraId.Trim(),
                        ["outputDirectory"] = null
                    };
                    await commandDispatcher.DispatchAsync(
                        new AmharcCommand(
                            AmharcCommandIds.RecordingStart,
                            EventSource.Api,
                            MatchId: cleanId,
                            Parameters: parameters),
                        ct);
                }

                var bound = await ResolveBoundMatchAsync(cleanId, ct);
                return Ok(BuildTelemetrySnapshot(bound));
            }
            else
            {
                if (recording.State == RecordingState.Recording)
                {
                    await commandDispatcher.DispatchAsync(
                        new AmharcCommand(AmharcCommandIds.RecordingStop, EventSource.Api),
                        ct);
                }

                var bound = await ResolveBoundMatchAsync(req.MatchId, ct);
                return Ok(BuildTelemetrySnapshot(bound));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Remote sideline recording '{Action}' failed", action);
            return StatusCode(502, new { error = "RECORDING_COMMAND_FAILED", detail = ex.Message });
        }
    }

    private async Task<Match?> ResolveBoundMatchAsync(string? matchId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(matchId) && IsSafeMatchIdentifier(matchId.Trim()))
        {
            var exact = await matches.GetByIdAsync(matchId.Trim(), ct);
            if (exact is not null) return exact;
        }

        try
        {
            var active = await matches.GetActiveMatchAsync(ct);
            if (active is not null) return active;
        }
        catch
        {
            /* fallback to most recent match below */
        }

        var all = await matches.GetAllAsync(ct);
        return all.OrderByDescending(m => m.UpdatedAt).FirstOrDefault();
    }

    private SidelineTelemetryResponse BuildTelemetrySnapshot(Match? boundMatch)
    {
        var isRec = recording.State == RecordingState.Recording;
        var rawElapsedSec = isRec
            ? Math.Max(0.0, recording.ElapsedSeconds)
            : Math.Max(0.0, clock.State.RecordingElapsedSeconds);
        var elapsedMs = (long)Math.Round(rawElapsedSec * 1000.0);

        StorageStatus? disk = null;
        try { disk = storage.Status; } catch { /* storage uninitialised in unit mock */ }

        var diskFreeGb = disk is not null
            ? Math.Round(Math.Max(0L, disk.AvailableBytes) / 1_073_741_824.0, 1)
            : 0.0;

        var camLabel = string.IsNullOrWhiteSpace(camera.Model)
            ? camera.Manufacturer
            : $"{camera.Manufacturer} {camera.Model}".Trim();

        return new SidelineTelemetryResponse(
            AgentVersion: CaptureAgentVersion,
            BoundMatchId: boundMatch?.MatchId,
            HomeTeam: boundMatch?.HomeTeam,
            AwayTeam: boundMatch?.AwayTeam,
            MatchStatus: boundMatch?.Status.ToString().ToLowerInvariant() ?? "unbound",
            HomeScoreDisplay: boundMatch?.HomeScoreDisplay ?? "0-00",
            AwayScoreDisplay: boundMatch?.AwayScoreDisplay ?? "0-00",
            RecordingState: recording.State.ToString().ToLowerInvariant(),
            RecordingActive: isRec,
            RecordingElapsedSeconds: Math.Round(rawElapsedSec, 2),
            RecordingElapsedMs: elapsedMs,
            SegmentCount: recording.SegmentCount,
            OutputDirectory: recording.OutputDirectory,
            CameraId: string.IsNullOrWhiteSpace(camera.CameraId) ? "primary" : camera.CameraId,
            CameraLabel: string.IsNullOrWhiteSpace(camLabel) ? "AXIS PTZ" : camLabel,
            CameraState: camera.ConnectionState.ToString().ToLowerInvariant(),
            DiskFreeGb: diskFreeGb,
            DiskAvailableMinutes: disk is not null ? Math.Round(disk.AvailableMinutes, 0) : 0,
            StorageWarning: disk?.WarningLevel.ToString().ToLowerInvariant() ?? "ok",
            ServerTimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public static bool IsSafeMatchIdentifier(string id) =>
        !string.IsNullOrWhiteSpace(id) &&
        id.Length <= 128 &&
        id.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !id.Contains("..", StringComparison.Ordinal);

    private static Sport MapSport(string? code) =>
        (code ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "hurling" => Sport.Hurling,
            "camogie" => Sport.Camogie,
            "ladies-football" or "lgfa" => Sport.LadiesFootball,
            _ => Sport.GaelicFootball
        };
}

public sealed record SidelineSessionBindRequest(
    string MatchId,
    string HomeTeam,
    string AwayTeam,
    string? Code = "football",
    string? Competition = "championship",
    string? PeriodStructure = "halves",
    string? Venue = null,
    string? Date = null);

public sealed record SidelineLiveStateRequest(
    string MatchId,
    string? Code,
    string? HomeTeam,
    string? AwayTeam,
    int PeriodNumber,
    string? PeriodLabel,
    int ClockSeconds,
    bool ClockRunning,
    int HomeGoals,
    int HomeTwoPoints,
    int HomePoints,
    int AwayGoals,
    int AwayTwoPoints,
    int AwayPoints);

public sealed record SidelineRecordingControlRequest(
    string? MatchId,
    string Action,
    string? CameraId = "primary");

public sealed record SidelineTelemetryResponse(
    string AgentVersion,
    string? BoundMatchId,
    string? HomeTeam,
    string? AwayTeam,
    string MatchStatus,
    string HomeScoreDisplay,
    string AwayScoreDisplay,
    string RecordingState,
    bool RecordingActive,
    double RecordingElapsedSeconds,
    long RecordingElapsedMs,
    int SegmentCount,
    string? OutputDirectory,
    string CameraId,
    string CameraLabel,
    string CameraState,
    double DiskFreeGb,
    double DiskAvailableMinutes,
    string StorageWarning,
    long ServerTimestampMs);
