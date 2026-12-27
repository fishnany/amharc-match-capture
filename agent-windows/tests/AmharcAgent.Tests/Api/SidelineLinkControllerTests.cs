using AmharcAgent.Api.Controllers;
using AmharcAgent.Core.Domain;
using AmharcAgent.Core.Interfaces;
using AmharcAgent.Core.Models;
using AmharcAgent.Data.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using DomainMatch = AmharcAgent.Core.Domain.Match;

namespace AmharcAgent.Tests.Api;

public class SidelineLinkControllerTests
{
    private static (
        SidelineLinkController Controller,
        Mock<IMatchRepository> Matches,
        Mock<IRecordingService> Recording,
        Mock<IOverlayService> Overlay,
        Mock<IAmharcCommandDispatcher> Dispatcher,
        Mock<IBroadcastPresentationPublicationScheduler> Broadcast) CreateHarness()
    {
        var matches = new Mock<IMatchRepository>();
        matches.Setup(m => m.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        matches.Setup(m => m.CreateAsync(It.IsAny<DomainMatch>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DomainMatch m, CancellationToken _) => m);
        matches.Setup(m => m.UpdateAsync(It.IsAny<DomainMatch>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DomainMatch m, CancellationToken _) => m);

        var recording = new Mock<IRecordingService>();
        recording.SetupGet(r => r.State).Returns(RecordingState.Recording);
        recording.SetupGet(r => r.ElapsedSeconds).Returns(312.45);
        recording.SetupGet(r => r.SegmentCount).Returns(2);

        var clock = new Mock<IMatchClockService>();
        clock.SetupGet(c => c.State).Returns(new ClockState(
            MatchClockSeconds: 240,
            RecordingElapsedSeconds: 310,
            IsRunning: true,
            CurrentPeriod: 1,
            PeriodStartTotalMatchElapsedSeconds: 0,
            ClockMode: "count_up",
            UpdatedAt: DateTimeOffset.UtcNow));

        var camera = new Mock<ICameraAdapter>();
        camera.SetupGet(c => c.CameraId).Returns("primary");
        camera.SetupGet(c => c.Manufacturer).Returns("AXIS");
        camera.SetupGet(c => c.Model).Returns("Q6128-E");
        camera.SetupGet(c => c.ConnectionState).Returns(CameraConnectionState.Connected);

        var storage = new Mock<IStorageMonitorService>();
        storage.SetupGet(s => s.Status).Returns(new StorageStatus(
            TotalBytes: 500L * 1_073_741_824L,
            UsedBytes: 100L * 1_073_741_824L,
            AvailableBytes: 400L * 1_073_741_824L,
            AvailableMinutes: 1800,
            RecordingDirectory: @"C:\AmharcRecordings",
            WarningLevel: StorageWarningLevel.Ok,
            IsExternalStorage: false));

        var overlay = new Mock<IOverlayService>();
        var dispatcher = new Mock<IAmharcCommandDispatcher>();
        var broadcast = new Mock<IBroadcastPresentationPublicationScheduler>();

        var controller = new SidelineLinkController(
            matches.Object,
            recording.Object,
            clock.Object,
            camera.Object,
            storage.Object,
            overlay.Object,
            dispatcher.Object,
            NullLogger<SidelineLinkController>.Instance,
            broadcast.Object);

        return (controller, matches, recording, overlay, dispatcher, broadcast);
    }

    [Fact]
    public async Task BindSession_CreatesReadyCaptureMatchWithIdenticalTaggerMatchId()
    {
        var (controller, matches, _, _, _, _) = CreateHarness();

        var res = await controller.BindSession(new SidelineSessionBindRequest(
            MatchId: "match-dub-ker-2026",
            HomeTeam: "Dublin",
            AwayTeam: "Kerry",
            Code: "football",
            Competition: "championship",
            PeriodStructure: "halves",
            Venue: "Croke Park",
            Date: "2026-12-27"));

        var ok = res.Should().BeOfType<OkObjectResult>().Subject;
        var snap = ok.Value.Should().BeOfType<SidelineTelemetryResponse>().Subject;

        snap.BoundMatchId.Should().Be("match-dub-ker-2026");
        snap.HomeTeam.Should().Be("Dublin");
        snap.AwayTeam.Should().Be("Kerry");
        snap.MatchStatus.Should().Be("ready");
        snap.RecordingActive.Should().BeTrue();
        snap.RecordingElapsedMs.Should().Be(312450);
        snap.CameraLabel.Should().Be("AXIS Q6128-E");
        snap.DiskFreeGb.Should().Be(400.0);

        matches.Verify(m => m.CreateAsync(
            It.Is<DomainMatch>(x => x.MatchId == "match-dub-ker-2026" && x.Sport == Sport.GaelicFootball),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PushLiveState_UpdatesScoreboardOverlayAndSchedulesBroadcastPublication()
    {
        var (controller, matches, _, overlay, _, broadcast) = CreateHarness();
        var existing = new DomainMatch
        {
            MatchId = "m-live-1",
            Sport = Sport.GaelicFootball,
            HomeTeam = "Galway",
            AwayTeam = "Mayo",
            Status = MatchStatus.Ready
        };
        matches.Setup(m => m.GetByIdAsync("m-live-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var res = await controller.PushLiveState(new SidelineLiveStateRequest(
            MatchId: "m-live-1",
            Code: "football",
            HomeTeam: "Galway",
            AwayTeam: "Mayo",
            PeriodNumber: 2,
            PeriodLabel: "2H",
            ClockSeconds: 915,
            ClockRunning: true,
            HomeGoals: 1,
            HomeTwoPoints: 2,
            HomePoints: 8,
            AwayGoals: 0,
            AwayTwoPoints: 1,
            AwayPoints: 11));

        var ok = res.Should().BeOfType<OkObjectResult>().Subject;
        var snap = ok.Value.Should().BeOfType<SidelineTelemetryResponse>().Subject;

        // 1 goal, two 2-pointers (4) + 8 single points = 1-12
        snap.MatchStatus.Should().Be("active");
        overlay.Verify(o => o.UpdateScore(1, 12, 0, 13), Times.Once);
        overlay.Verify(o => o.UpdateClock(915, 2), Times.Once);
        broadcast.Verify(b => b.RequestPublication("m-live-1"), Times.Once);
    }

    [Fact]
    public async Task ControlRecording_DispatchesStartCommandWhenIdle()
    {
        var (controller, _, recording, _, dispatcher, _) = CreateHarness();
        recording.SetupGet(r => r.State).Returns(RecordingState.Idle);

        var res = await controller.ControlRecording(
            new SidelineRecordingControlRequest("m-rec-1", "start", "primary"));

        res.Should().BeOfType<OkObjectResult>();
        dispatcher.Verify(d => d.DispatchAsync(
            It.Is<AmharcCommand>(c =>
                c.CommandId == AmharcCommandIds.RecordingStart &&
                c.MatchId == "m-rec-1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
