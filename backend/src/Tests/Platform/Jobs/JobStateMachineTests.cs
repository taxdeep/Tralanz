using Citus.Platform.Core.Jobs;

namespace Tests.Platform.Jobs;

public sealed class JobStateMachineTests
{
    [Theory]
    [InlineData(JobStatuses.Queued, JobStatuses.Running)]
    [InlineData(JobStatuses.Queued, JobStatuses.Cancelled)]
    [InlineData(JobStatuses.Running, JobStatuses.Succeeded)]
    [InlineData(JobStatuses.Running, JobStatuses.Failed)]
    [InlineData(JobStatuses.Running, JobStatuses.Queued)]
    [InlineData(JobStatuses.Running, JobStatuses.Cancelled)]
    public void Legal_transitions_are_allowed(string from, string to)
    {
        Assert.True(JobStateMachine.CanTransition(from, to));
        JobStateMachine.EnsureTransition(from, to);
    }

    [Theory]
    [InlineData(JobStatuses.Queued, JobStatuses.Succeeded)]
    [InlineData(JobStatuses.Queued, JobStatuses.Failed)]
    [InlineData(JobStatuses.Queued, JobStatuses.Queued)]
    [InlineData(JobStatuses.Running, JobStatuses.Running)]
    [InlineData(JobStatuses.Succeeded, JobStatuses.Running)]
    [InlineData(JobStatuses.Succeeded, JobStatuses.Queued)]
    [InlineData(JobStatuses.Failed, JobStatuses.Running)]
    [InlineData(JobStatuses.Failed, JobStatuses.Queued)]
    [InlineData(JobStatuses.Cancelled, JobStatuses.Running)]
    [InlineData(JobStatuses.Cancelled, JobStatuses.Queued)]
    [InlineData("bogus", JobStatuses.Running)]
    [InlineData(JobStatuses.Queued, "bogus")]
    public void Illegal_transitions_are_rejected(string from, string to)
    {
        Assert.False(JobStateMachine.CanTransition(from, to));
        Assert.Throws<InvalidOperationException>(() => JobStateMachine.EnsureTransition(from, to));
    }

    [Fact]
    public void Unknown_or_null_statuses_are_never_transitionable()
    {
        Assert.False(JobStateMachine.CanTransition(null, JobStatuses.Running));
        Assert.False(JobStateMachine.CanTransition(JobStatuses.Queued, null));
    }

    [Theory]
    [InlineData(JobStatuses.Queued, false)]
    [InlineData(JobStatuses.Running, false)]
    [InlineData(JobStatuses.Succeeded, true)]
    [InlineData(JobStatuses.Failed, true)]
    [InlineData(JobStatuses.Cancelled, true)]
    [InlineData("bogus", false)]
    public void Terminal_status_classification(string status, bool terminal)
    {
        Assert.Equal(terminal, JobStatuses.IsTerminal(status));
    }

    [Fact]
    public void Active_and_retryable_status_classification()
    {
        Assert.True(JobStatuses.IsActive(JobStatuses.Queued));
        Assert.True(JobStatuses.IsActive(JobStatuses.Running));
        Assert.False(JobStatuses.IsActive(JobStatuses.Succeeded));

        Assert.True(JobStatuses.IsRetryable(JobStatuses.Failed));
        Assert.True(JobStatuses.IsRetryable(JobStatuses.Cancelled));
        Assert.False(JobStatuses.IsRetryable(JobStatuses.Queued));
        Assert.False(JobStatuses.IsRetryable(JobStatuses.Running));
        Assert.False(JobStatuses.IsRetryable(JobStatuses.Succeeded));

        Assert.True(JobStatuses.IsKnown("failed"));
        Assert.False(JobStatuses.IsKnown("FAILED"));
        Assert.Equal(5, JobStatuses.All.Count);
    }

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(4, 120)]
    [InlineData(5, 240)]
    [InlineData(6, 480)]
    [InlineData(7, 600)]
    [InlineData(8, 600)]
    [InlineData(50, 600)]
    [InlineData(0, 15)]
    [InlineData(-3, 15)]
    public void Retry_backoff_is_exponential_and_capped_at_ten_minutes(int attempts, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), JobStateMachine.ComputeRetryDelay(attempts));
    }

    [Fact]
    public void Should_retry_compares_attempts_to_max_attempts()
    {
        Assert.True(JobStateMachine.ShouldRetry(1, 3));
        Assert.True(JobStateMachine.ShouldRetry(2, 3));
        Assert.False(JobStateMachine.ShouldRetry(3, 3));
        Assert.False(JobStateMachine.ShouldRetry(4, 3));
        Assert.False(JobStateMachine.ShouldRetry(1, 1));
        Assert.True(JobStateMachine.ShouldRetry(0, 0));
    }

    [Fact]
    public void Next_available_at_adds_the_backoff_delay()
    {
        var now = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(now.AddSeconds(15), JobStateMachine.NextAvailableAt(now, 1));
        Assert.Equal(now.AddMinutes(10), JobStateMachine.NextAvailableAt(now, 9));
    }
}
