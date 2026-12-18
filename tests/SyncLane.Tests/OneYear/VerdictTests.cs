using OneYear;

namespace SyncLane.Tests.OneYear;

public sealed class VerdictTests
{
    private static readonly Dictionary<(string, string), int> Truth = new()
    {
        [("acct-01", "o1")] = 3,
        [("acct-01", "o2")] = 1,
        [("acct-01", "o3")] = 2,
        [("acct-02", "o1")] = 1,
        [("acct-02", "o2")] = 4
    };

    [Fact]
    public void A_copy_that_holds_every_order_in_its_version_is_perfect()
    {
        var verdict = Verdict.Compare(Truth, Truth.Select(pair => (pair.Key.Item1, pair.Key.Item2, pair.Value)));

        Assert.Equal(new Verdict(5, 5, 0, 0, 0, 0, 0), verdict);
        Assert.True(verdict.Perfect);
    }

    [Fact]
    public void Missing_old_made_up_and_unknown_orders_are_each_counted_once()
    {
        var verdict = Verdict.Compare(Truth,
        [
            ("acct-01", "o1", 3),   // right
            ("acct-01", "o2", 1),   // right
            ("acct-01", "o3", 1),   // older than the API's
            ("acct-02", "o2", 5),   // a version the API never had
            ("acct-02", "o9", 1)    // not in the API; acct-02/o1 is missing
        ]);

        Assert.Equal(new Verdict(Expected: 5, Matched: 2, Missing: 1, Stale: 1, Ahead: 1, Extra: 1, Duplicates: 0), verdict);
        Assert.False(verdict.Perfect);
    }

    [Fact]
    public void An_order_held_twice_counts_once_with_its_highest_version_and_once_as_a_duplicate()
    {
        var held = Truth.Select(pair => (pair.Key.Item1, pair.Key.Item2, pair.Value)).Append(("acct-01", "o1", 2)).ToList();

        var verdict = Verdict.Compare(Truth, held);

        Assert.Equal(new Verdict(5, 5, 0, 0, 0, 0, 1), verdict);
        Assert.False(verdict.Perfect);
    }

    [Fact]
    public void The_same_id_in_two_accounts_is_two_orders()
    {
        var verdict = Verdict.Compare(Truth, [("acct-01", "o1", 3), ("acct-02", "o1", 1)]);

        Assert.Equal(2, verdict.Matched);
        Assert.Equal(3, verdict.Missing);
        Assert.Equal(0, verdict.Duplicates);
    }
}
