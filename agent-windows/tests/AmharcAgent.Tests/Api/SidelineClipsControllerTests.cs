using AmharcAgent.Api.Controllers;
using AmharcAgent.Core.Domain;
using AmharcAgent.Core.Interfaces;
using AmharcAgent.Core.Models;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AmharcAgent.Tests.Api;

public class SidelineClipsControllerTests
{
    [Fact]
    public void GetClockAnchor_ReturnsLiveRecordingElapsedWhenRecordingActive()
    {
        var recording = new Mock<IRecordingService>();
        recording.SetupGet(r => r.State).Returns(RecordingState.Recording);
        recording.SetupGet(r => r.ElapsedSeconds).Returns(742.6);
        recording.SetupGet(r => r.SegmentCount).Returns(3);
        recording.SetupGet(r => r.OutputDirectory).Returns(@"C:\AmharcRecordings\m1");

        var clock = new Mock<IMatchClockService>();
        clock.SetupGet(c => c.State).Returns(new ClockState(
            MatchClockSeconds: 615,
            RecordingElapsedSeconds: 700,
            IsRunning: true,
            CurrentPeriod: 1,
            PeriodStartTotalMatchElapsedSeconds: 0,
            ClockMode: "count_up",
            UpdatedAt: DateTimeOffset.UtcNow));

        var settings = new AgentSettings { SegmentDurationSeconds = 300 };
        var controller = new SidelineClipsController(
            recording.Object,
            clock.Object,
            settings,
            NullLogger<SidelineClipsController>.Instance);

        var actionResult = controller.GetClockAnchor().Should().BeOfType<OkObjectResult>().Subject;
        var payload = actionResult.Value.Should().BeOfType<SidelineClockAnchorResponse>().Subject;

        payload.RecordingState.Should().Be("recording");
        payload.RecordingElapsedSeconds.Should().Be(743);
        payload.MatchClockSeconds.Should().Be(615);
        payload.CurrentPeriod.Should().Be(1);
        payload.IsClockRunning.Should().BeTrue();
        payload.SegmentCount.Should().Be(3);
    }

    [Fact]
    public void BuildSegmentSlicePlan_MapsRequestedStartIntoCorrectMkvSegmentOffset()
    {
        var now = DateTimeOffset.UtcNow;
        var segments = new List<RecordingSegmentInfo>
        {
            new(0, @"C:\rec\m1_000.mkv", now, now.AddMinutes(5), true, 300.0, 10_000),
            new(1, @"C:\rec\m1_001.mkv", now.AddMinutes(5), now.AddMinutes(10), true, 300.0, 10_000),
            new(2, @"C:\rec\m1_002.mkv", now.AddMinutes(10), null, false, null, 4_000),
        };

        var plan1 = SidelineClipsController.BuildSegmentSlicePlan(segments, null, 145.5, 300);
        plan1.Should().NotBeNull();
        plan1!.Value.SourceFilePath.Should().Be(@"C:\rec\m1_000.mkv");
        plan1.Value.OffsetInFileSeconds.Should().BeApproximately(145.5, 0.001);

        var plan2 = SidelineClipsController.BuildSegmentSlicePlan(segments, null, 425.0, 300);
        plan2.Should().NotBeNull();
        plan2!.Value.SourceFilePath.Should().Be(@"C:\rec\m1_001.mkv");
        plan2.Value.OffsetInFileSeconds.Should().BeApproximately(125.0, 0.001);

        // Active growing segment 2 beyond 600s
        var plan3 = SidelineClipsController.BuildSegmentSlicePlan(segments, null, 640.0, 300);
        plan3.Should().NotBeNull();
        plan3!.Value.SourceFilePath.Should().Be(@"C:\rec\m1_002.mkv");
        plan3.Value.OffsetInFileSeconds.Should().BeApproximately(40.0, 0.001);
    }

    [Fact]
    public async Task GetClip_RejectsPathTraversalAndNegativeStart()
    {
        var recording = new Mock<IRecordingService>();
        recording.Setup(r => r.GetSegments()).Returns([]);
        var clock = new Mock<IMatchClockService>();
        var settings = new AgentSettings();
        var controller = new SidelineClipsController(
            recording.Object,
            clock.Object,
            settings,
            NullLogger<SidelineClipsController>.Instance);

        var traversal = await controller.GetClip("../evil", 10, 12);
        traversal.Should().BeOfType<BadRequestObjectResult>();

        var negative = await controller.GetClip("m1", -5, 12);
        negative.Should().BeOfType<BadRequestObjectResult>();
    }
}
