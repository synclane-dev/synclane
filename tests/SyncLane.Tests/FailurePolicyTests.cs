using SyncLane.Running;
using SyncLane.Tests.Support;

namespace SyncLane.Tests;

public class FailurePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly QueueOptions Queue =
        new SyncLaneOptions().AddQueue("stores", queue => queue.Snapshot<ProductHandler>("products")).Queue("stores");

    // Job 0 has no spread, so its delays are the plain ones.
    private const long Unspread = 0;

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(4, 60)]
    [InlineData(16, 60)]
    public void The_delay_starts_at_fifteen_seconds_and_doubles_up_to_a_minute(int attempt, int seconds)
    {
        var outcome = FailurePolicy.Decide(Queue, attempt, new TimeoutException("slow"), Now, Unspread);

        Assert.Equal(new FailureOutcome(JobStatus.Failed, Now.AddSeconds(seconds)), outcome);
    }

    [Fact]
    public void A_job_rides_out_a_quarter_of_an_hour_of_failures_before_it_is_deferred()
    {
        var waited = Enumerable.Range(1, Queue.MaxAttempts - 1)
            .Aggregate(TimeSpan.Zero, (sum, attempt) => sum + FailurePolicy.Delay(Queue, attempt, new TimeoutException("slow"), Unspread));

        Assert.True(waited >= TimeSpan.FromMinutes(14), $"A job is deferred after {waited.TotalMinutes:F1} minutes of failures.");
        Assert.True(waited <= TimeSpan.FromMinutes(17), $"A job is deferred only after {waited.TotalMinutes:F1} minutes of failures.");
    }

    [Fact]
    public void Jobs_that_failed_together_wait_up_to_a_fifth_longer_each_and_always_the_same()
    {
        var waits = Enumerable.Range(1, 1000)
            .Select(id => FailurePolicy.Delay(Queue, 1, new TimeoutException("slow"), id))
            .ToList();

        Assert.All(waits, wait => Assert.InRange(wait, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(18)));
        Assert.True(waits.Distinct().Count() > 900, "The waits of 1,000 jobs should hardly ever coincide.");
        Assert.InRange(waits.Average(wait => wait.TotalSeconds), 16, 17);
        Assert.Equal(waits[41], FailurePolicy.Delay(Queue, 1, new TimeoutException("slow"), 42));
    }

    [Fact]
    public void Jobs_that_failed_together_still_wake_apart_once_their_delay_stopped_growing()
    {
        var waits = Enumerable.Range(1, 1000)
            .Select(id => FailurePolicy.Delay(Queue, 9, new TimeoutException("slow"), id))
            .ToList();

        Assert.All(waits, wait => Assert.InRange(wait, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(72)));
        Assert.True(waits.Distinct().Count() > 900, "The waits of 1,000 jobs should hardly ever coincide.");
    }

    [Fact]
    public void The_doubling_stops_at_the_maximum()
    {
        Assert.Equal(TimeSpan.FromHours(1), FailurePolicy.Backoff(12, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromHours(1), FailurePolicy.Backoff(5000, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)));
    }

    [Fact]
    public void A_throttled_job_waits_longer_than_a_failed_one()
    {
        var throttled = FailurePolicy.Decide(Queue, 1, new JobThrottledException("429"), Now, Unspread);
        var again = FailurePolicy.Decide(Queue, 3, new JobThrottledException("429"), Now, Unspread);

        Assert.Equal(Now.AddMinutes(5), throttled.NextRunAt);
        Assert.Equal(Now.AddMinutes(20), again.NextRunAt);
    }

    [Fact]
    public void A_wait_named_by_the_other_side_is_used_as_it_is()
    {
        var wrapped = new InvalidOperationException("page failed", new JobThrottledException("429", TimeSpan.FromSeconds(90)));

        Assert.Equal(Now.AddSeconds(90), FailurePolicy.Decide(Queue, 2, wrapped, Now, Unspread).NextRunAt);
    }

    [Fact]
    public void The_last_regular_attempt_defers_the_job_and_the_one_after_abandons_it()
    {
        var failure = new TimeoutException("slow");

        Assert.Equal(JobStatus.Failed, FailurePolicy.Decide(Queue, 16, failure, Now, Unspread).Status);
        Assert.Equal(new FailureOutcome(JobStatus.Deferred, Now), FailurePolicy.Decide(Queue, 17, failure, Now, Unspread));
        Assert.Equal(new FailureOutcome(JobStatus.Abandoned, Now), FailurePolicy.Decide(Queue, 18, failure, Now, Unspread));
    }

    [Fact]
    public void A_handler_can_abandon_a_job_at_once()
    {
        var revoked = new InvalidOperationException("page failed", new JobAbandonedException("Access was revoked."));

        Assert.Equal(new FailureOutcome(JobStatus.Abandoned, Now), FailurePolicy.Decide(Queue, 1, revoked, Now, Unspread));
    }

    [Fact]
    public void The_stored_error_names_every_exception_in_the_chain()
    {
        var failure = new InvalidOperationException("Page 3 failed.", new TimeoutException("No answer in 30 s."));

        Assert.Equal("InvalidOperationException: Page 3 failed. -> TimeoutException: No answer in 30 s.", ErrorText.Describe(failure));
    }

    [Fact]
    public void The_stored_error_is_cut_to_a_fixed_length()
    {
        var text = ErrorText.Describe(new InvalidOperationException(new string('x', 3 * ErrorText.MaxLength)));

        Assert.Equal(ErrorText.MaxLength, text.Length);
    }
}
