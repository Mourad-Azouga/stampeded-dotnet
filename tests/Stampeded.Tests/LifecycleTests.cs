namespace Stampeded.Tests;

// The C ABI is the authority; this table pins the upstream 0.11 rules so a silent change fails here.
public sealed class LifecycleTests
{
    private static readonly Dictionary<(JobState From, string Event), JobState> Legal = new()
    {
        [(JobState.Available, JobEvents.Claim)] = JobState.Executing,
        [(JobState.Retryable, JobEvents.Claim)] = JobState.Executing,
        [(JobState.Executing, JobEvents.Complete)] = JobState.Completed,
        [(JobState.Executing, JobEvents.Retry)] = JobState.Retryable,
        [(JobState.Executing, JobEvents.Release)] = JobState.Available,
        [(JobState.Executing, JobEvents.Discard)] = JobState.Discarded,
        [(JobState.Retryable, JobEvents.Discard)] = JobState.Discarded,
        [(JobState.Available, JobEvents.Cancel)] = JobState.Cancelled,
        [(JobState.Retryable, JobEvents.Cancel)] = JobState.Cancelled,
        [(JobState.Claimed, JobEvents.Reclaim)] = JobState.Retryable,
        [(JobState.Executing, JobEvents.Reclaim)] = JobState.Retryable,
        [(JobState.Discarded, JobEvents.Resurrect)] = JobState.Available,
        [(JobState.Cancelled, JobEvents.Resurrect)] = JobState.Available,
    };

    private static readonly string[] AllEvents =
    [
        JobEvents.Claim, JobEvents.Complete, JobEvents.Retry, JobEvents.Release,
        JobEvents.Discard, JobEvents.Cancel, JobEvents.Reclaim, JobEvents.Resurrect
    ];

    public static TheoryData<JobState, string> EveryStateAndEvent()
    {
        var data = new TheoryData<JobState, string>();
        foreach (var state in Enum.GetValues<JobState>())
            foreach (var lifecycleEvent in AllEvents)
                data.Add(state, lifecycleEvent);
        return data;
    }

    [Fact]
    public void TheLoadedLibraryListsEveryCSharpStateInUpstreamOrder() =>
        Assert.Equal(["available", "claimed", "executing", "retryable", "completed", "discarded", "cancelled"],
            JobLifecycle.States);

    [Fact]
    public void TheLoadedLibraryListsEveryEventIncludingResurrect() =>
        Assert.Equal(AllEvents, JobLifecycle.Events);

    [Fact]
    public void EveryUpstreamStateParsesToAJobState() =>
        Assert.All(JobLifecycle.States, name => Assert.Equal(name, JobLifecycle.StateName(JobLifecycle.ParseState(name))));

    [Theory]
    [MemberData(nameof(EveryStateAndEvent))]
    public void EveryTransitionMatchesTheUpstreamStateMachine(JobState state, string lifecycleEvent)
    {
        var legal = Legal.TryGetValue((state, lifecycleEvent), out var expected);
        Assert.Equal(legal, JobLifecycle.TryApply(state, lifecycleEvent, out var next));
        Assert.Equal(legal, JobLifecycle.CanApply(state, lifecycleEvent));
        Assert.Equal(legal ? expected : default, next);
    }

    [Theory]
    [InlineData(JobState.Discarded)]
    [InlineData(JobState.Cancelled)]
    public void ResurrectReturnsAGivenUpJobToAvailable(JobState state)
    {
        Assert.True(JobLifecycle.TryApply(state, JobEvents.Resurrect, out var next));
        Assert.Equal(JobState.Available, next);
    }

    [Fact]
    public void ACompletedJobStaysCompleted() =>
        Assert.All(AllEvents, lifecycleEvent => Assert.False(JobLifecycle.CanApply(JobState.Completed, lifecycleEvent)));

    [Fact]
    public void CancelNeverTouchesARunningJob()
    {
        Assert.False(JobLifecycle.CanApply(JobState.Executing, JobEvents.Cancel));
        Assert.False(JobLifecycle.CanApply(JobState.Claimed, JobEvents.Cancel));
    }

    [Fact]
    public void AnUnknownEventPreservesTheUpstreamError()
    {
        var exception = Assert.Throws<StampededException>(() => JobLifecycle.TryApply(JobState.Available, "revive", out _));
        Assert.Equal("lifecycle_apply", exception.Operation);
        Assert.Contains("revive", exception.Message);
    }

    [Fact]
    public void InvalidLifecycleArgumentsAreRejectedBeforeTheAbi()
    {
        Assert.Throws<ArgumentException>(() => JobLifecycle.TryApply(JobState.Available, "claim\0", out _));
        Assert.Throws<ArgumentException>(() => JobLifecycle.TryApply(JobState.Available, " ", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => JobLifecycle.TryApply((JobState)42, JobEvents.Claim, out _));
    }

    [Theory]
    [InlineData("0 3 * * *", "UTC", DstPolicy.WallClock)]
    [InlineData("30 2 * * *", "Europe/Paris", DstPolicy.WallClock)]
    [InlineData("*/5 * * * *", "UTC", DstPolicy.Instant)]
    [InlineData("15 * * * *", "America/New_York", DstPolicy.Instant)]
    [InlineData("0 0 1 * mon", "Africa/Casablanca", DstPolicy.WallClock)]
    public void CronCheckSuggestsTheDaemonsDstPolicy(string expression, string timeZone, DstPolicy expected) =>
        Assert.Equal(expected, StampededCron.Check(expression, timeZone));

    [Fact]
    public void CronCheckDefaultsToUtc() => Assert.Equal(DstPolicy.WallClock, StampededCron.Check("0 3 * * *"));

    [Fact]
    public void CronCheckRejectsAnUnknownTimeZoneWithTheUpstreamReason()
    {
        // The daemon refuses to register this zone; schema 6 only protects schedules already stored with it.
        var exception = Assert.Throws<StampededException>(() => StampededCron.Check("0 3 * * *", "Mars/Olympus_Mons"));
        Assert.Equal("cron_check", exception.Operation);
        Assert.Contains("Mars/Olympus_Mons", exception.Message);
    }

    [Theory]
    [InlineData("not a cron")]
    [InlineData("61 * * * *")]
    [InlineData("* * * *")]
    public void CronCheckRejectsAnInvalidExpression(string expression) =>
        Assert.Throws<StampededException>(() => StampededCron.Check(expression));

    [Fact]
    public void CronArgumentsAreValidatedBeforeTheAbi()
    {
        Assert.Throws<ArgumentException>(() => StampededCron.Check("0 3 * * *\0"));
        Assert.Throws<ArgumentException>(() => StampededCron.Check("0 3 * * *", ""));
    }
}
