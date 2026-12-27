using System.Diagnostics;
using System.Globalization;
using AmharcAgent.Core.Domain;
using AmharcAgent.Core.Interfaces;
using AmharcAgent.Core.Models;
using Microsoft.AspNetCore.Mvc;

namespace AmharcAgent.Api.Controllers;

/// <summary>
/// LAN Sideline Intelligence Bridge for AMHARC Tagging &amp; AMHARC AI Agent.
/// Exposes zero-ceremony throw-in clock anchoring and sub-second MP4 clip slicing
/// from active or completed MKV recording segments (with HTTP byte-range support
/// for iPad Safari / Chrome inline video playback).
/// </summary>
[ApiController]
[Route("api/sideline")]
public class SidelineClipsController(
    IRecordingService recording,
    IMatchClockService clock,
    AgentSettings settings,
    ILogger<SidelineClipsController> logger) : ControllerBase
{
    private const string KnownWindowsFfmpegPath =
        @"C:\AMHARC\Runtime\ffmpeg\9.0\ffmpeg-n9.0-latest-win64-gpl-9.0\bin\ffmpeg.exe";

    [HttpGet("clock-anchor")]
    public IActionResult GetClockAnchor()
    {
        var clockState = clock.State;
        var liveRecordingElapsed = recording.State == RecordingState.Recording
            ? (int)Math.Round(recording.ElapsedSeconds)
            : clockState.RecordingElapsedSeconds;

        return Ok(new SidelineClockAnchorResponse(
            RecordingState: recording.State.ToString().ToLowerInvariant(),
            RecordingElapsedSeconds: Math.Max(0, liveRecordingElapsed),
            MatchClockSeconds: Math.Max(0, clockState.MatchClockSeconds),
            CurrentPeriod: clockState.CurrentPeriod,
            IsClockRunning: clockState.IsRunning,
            SegmentCount: recording.SegmentCount,
            SegmentDurationSeconds: Math.Max(10, settings.SegmentDurationSeconds),
            OutputDirectory: recording.OutputDirectory,
            ServerTimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    [HttpGet("clip")]
    public async Task<IActionResult> GetClip(
        [FromQuery] string matchId,
        [FromQuery] double startSeconds,
        [FromQuery] double durationSeconds = 12,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(matchId))
        {
            return BadRequest(new { error = "matchId is required." });
        }

        // Guard against path traversal in matchId
        if (matchId.IndexOfAny(['/', '\\', ':']) >= 0 || matchId.Contains("..", StringComparison.Ordinal))
        {
            return BadRequest(new { error = "Invalid matchId." });
        }

        if (!double.IsFinite(startSeconds) || startSeconds < 0)
        {
            return BadRequest(new { error = "startSeconds must be a non-negative number." });
        }

        var clampedDuration = Math.Clamp(double.IsFinite(durationSeconds) ? durationSeconds : 12.0, 2.0, 45.0);
        var segments = ResolveCandidateFiles(matchId, out var remuxedMp4Path);

        if (remuxedMp4Path is null && segments.Count == 0)
        {
            return NotFound(new
            {
                error = "RECORDING_NOT_FOUND",
                detail = $"No active or recorded media segments found for match '{matchId}'."
            });
        }

        var cacheDir = Path.Combine(Path.GetTempPath(), "amharc-sideline-clips", matchId);
        Directory.CreateDirectory(cacheDir);
        var cacheFileName =
            $"clip_{Math.Round(startSeconds * 10):0}_{Math.Round(clampedDuration * 10):0}.mp4";
        var cachedClipPath = Path.Combine(cacheDir, cacheFileName);

        if (System.IO.File.Exists(cachedClipPath) && new FileInfo(cachedClipPath).Length > 1024)
        {
            return PhysicalFile(cachedClipPath, "video/mp4", enableRangeProcessing: true);
        }

        var slicePlan = BuildSegmentSlicePlan(
            segments,
            remuxedMp4Path,
            startSeconds,
            Math.Max(10, settings.SegmentDurationSeconds));

        if (slicePlan is null)
        {
            return NotFound(new
            {
                error = "CLIP_WINDOW_OUT_OF_RANGE",
                detail = $"Requested start {startSeconds:0.0}s is outside recorded segments."
            });
        }

        var ffmpegExe = ResolveFfmpegExecutable(settings.FfmpegPath);
        var extracted = await ExtractMp4ClipAsync(
            ffmpegExe,
            slicePlan.Value.SourceFilePath,
            slicePlan.Value.OffsetInFileSeconds,
            clampedDuration,
            cachedClipPath,
            ct);

        if (!extracted || !System.IO.File.Exists(cachedClipPath))
        {
            return StatusCode(502, new
            {
                error = "CLIP_EXTRACTION_FAILED",
                detail = "FFmpeg could not extract the requested sideline clip."
            });
        }

        return PhysicalFile(cachedClipPath, "video/mp4", enableRangeProcessing: true);
    }

    public static (string SourceFilePath, double OffsetInFileSeconds)? BuildSegmentSlicePlan(
        IReadOnlyList<RecordingSegmentInfo> segments,
        string? remuxedMp4Path,
        double requestedStartSeconds,
        int defaultSegmentDurationSeconds)
    {
        if (!string.IsNullOrWhiteSpace(remuxedMp4Path) && System.IO.File.Exists(remuxedMp4Path))
        {
            return (remuxedMp4Path, Math.Max(0, requestedStartSeconds));
        }

        if (segments.Count == 0)
        {
            return null;
        }

        var ordered = segments.OrderBy(s => s.SegmentNumber).ToList();
        double cumulative = 0;
        var fallbackDur = Math.Max(10.0, defaultSegmentDurationSeconds);

        foreach (var seg in ordered)
        {
            var segDur = seg.DurationSeconds is > 0 ? seg.DurationSeconds.Value : fallbackDur;
            if (requestedStartSeconds < cumulative + segDur)
            {
                return (seg.FilePath, Math.Max(0, requestedStartSeconds - cumulative));
            }
            cumulative += segDur;
        }

        // If live active last segment is still growing beyond nominal duration, clamp into last segment
        var last = ordered[^1];
        var lastStart = Math.Max(0, cumulative - (last.DurationSeconds is > 0 ? last.DurationSeconds.Value : fallbackDur));
        if (requestedStartSeconds >= lastStart && !last.IsComplete)
        {
            return (last.FilePath, Math.Max(0, requestedStartSeconds - lastStart));
        }

        return null;
    }

    public static string ResolveFfmpegExecutable(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) &&
            !string.Equals(configuredPath, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase) &&
            System.IO.File.Exists(configuredPath))
        {
            return configuredPath;
        }

        if (System.IO.File.Exists(KnownWindowsFfmpegPath))
        {
            return KnownWindowsFfmpegPath;
        }

        return string.IsNullOrWhiteSpace(configuredPath) ? "ffmpeg.exe" : configuredPath;
    }

    private IReadOnlyList<RecordingSegmentInfo> ResolveCandidateFiles(
        string matchId,
        out string? remuxedMp4Path)
    {
        remuxedMp4Path = null;
        var activeSegments = recording.GetSegments()
            .Where(s => System.IO.File.Exists(s.FilePath) &&
                        Path.GetFileName(s.FilePath).StartsWith(matchId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.SegmentNumber)
            .ToList();

        if (!string.IsNullOrWhiteSpace(recording.OutputDirectory) &&
            Directory.Exists(recording.OutputDirectory))
        {
            var mp4 = Directory.GetFiles(recording.OutputDirectory, $"{matchId}*.mp4")
                .OrderByDescending(f => new FileInfo(f).Length)
                .FirstOrDefault();
            if (mp4 is not null)
            {
                remuxedMp4Path = mp4;
            }
        }

        if (activeSegments.Count > 0 || remuxedMp4Path is not null)
        {
            return activeSegments;
        }

        var matchRoot = Path.Combine(settings.RecordingDirectory, matchId);
        if (!Directory.Exists(matchRoot))
        {
            return [];
        }

        remuxedMp4Path = Directory.GetFiles(matchRoot, "*.mp4", SearchOption.AllDirectories)
            .OrderByDescending(f => new FileInfo(f).Length)
            .FirstOrDefault();

        var mkvs = Directory.GetFiles(matchRoot, "*.mkv", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select((path, idx) => new RecordingSegmentInfo(
                SegmentNumber: idx,
                FilePath: path,
                StartTimestamp: System.IO.File.GetCreationTimeUtc(path),
                EndTimestamp: System.IO.File.GetLastWriteTimeUtc(path),
                IsComplete: true,
                DurationSeconds: settings.SegmentDurationSeconds,
                FileSizeBytes: new FileInfo(path).Length))
            .ToList();

        return mkvs;
    }

    private async Task<bool> ExtractMp4ClipAsync(
        string ffmpegExe,
        string sourcePath,
        double offsetSeconds,
        double durationSeconds,
        string targetMp4Path,
        CancellationToken ct)
    {
        var ss = offsetSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var dur = durationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        var tempOut = $"{targetMp4Path}.{Guid.NewGuid():N}.tmp.mp4";

        // Fast stream-copy remux (<400ms on local SSD)
        var copyArgs =
            $"-hide_banner -loglevel error -y -ss {ss} -i \"{sourcePath}\" -t {dur} -c:v copy -c:a aac -movflags +faststart -f mp4 \"{tempOut}\"";

        try
        {
            if (await RunFfmpegProcessAsync(ffmpegExe, copyArgs, ct) &&
                System.IO.File.Exists(tempOut) &&
                new FileInfo(tempOut).Length > 1024)
            {
                System.IO.File.Move(tempOut, targetMp4Path, overwrite: true);
                return true;
            }

            // Fallback to ultrafast H.264 keyframe-accurate transcode if segment lacked early keyframe
            var transcodeArgs =
                $"-hide_banner -loglevel error -y -ss {ss} -i \"{sourcePath}\" -t {dur} -c:v libx264 -preset ultrafast -crf 25 -c:a aac -movflags +faststart -f mp4 \"{tempOut}\"";
            if (await RunFfmpegProcessAsync(ffmpegExe, transcodeArgs, ct) &&
                System.IO.File.Exists(tempOut) &&
                new FileInfo(tempOut).Length > 1024)
            {
                System.IO.File.Move(tempOut, targetMp4Path, overwrite: true);
                return true;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "FFmpeg sideline clip slice failed for {Source}", sourcePath);
        }
        finally
        {
            if (System.IO.File.Exists(tempOut))
            {
                try { System.IO.File.Delete(tempOut); } catch { /* ignore cleanup race */ }
            }
        }

        return false;
    }

    private static async Task<bool> RunFfmpegProcessAsync(
        string ffmpegExe,
        string arguments,
        CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            }
        };

        if (!proc.Start())
        {
            return false;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
        await proc.WaitForExitAsync(timeoutCts.Token);
        return proc.ExitCode == 0;
    }
}

public record SidelineClockAnchorResponse(
    string RecordingState,
    int RecordingElapsedSeconds,
    int MatchClockSeconds,
    int CurrentPeriod,
    bool IsClockRunning,
    int SegmentCount,
    int SegmentDurationSeconds,
    string? OutputDirectory,
    long ServerTimestampMs);
