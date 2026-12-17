using rNotice.Core.Rules;
using rNotice.Core.Scheduling;

namespace rNotice.Tests;

public class DraftsTests
{
    // Canada Central Standard Time is UTC−6 all year.
    private static readonly TimeZoneInfo Cst = TimeZoneInfo.FindSystemTimeZoneById("Canada Central Standard Time");
    private static readonly WorkHours Hours = new(new TimeOnly(8, 0), new TimeOnly(16, 0), Cst,
        new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday });

    /// <summary>Thursday 17 December 2026, local time.</summary>
    private static DateTimeOffset T(int h, int m = 0, int day = 17) => new DateTimeOffset(2026, 12, day, h, m, 0, TimeSpan.FromHours(-6)).ToUniversalTime();
    private static readonly DateOnly Today = new(2026, 12, 17);

    private static Draft D(string id, DateTimeOffset edited, params string[] to) => new(id, "Re: " + id, to, edited, "https://outlook.office.com/x");

    [Fact]
    public void Unsent_means_addressed_idle_recent_and_not_ignored()
    {
        var all = new[]
        {
            D("typing", T(9, 55), "Dana"),            // edited 5 min ago: you're probably still on it
            D("forgot", T(9, 30), "Dana"),
            D("older", T(9, 0, day: 15), "Sam"),
            D("note", T(9, 0)),                       // no recipient: a note to self
            D("stale", T(9, 0, day: 1), "Sam"),       // over a week: abandoned
            D("ignored", T(9, 0), "Cat"),
        };
        var unsent = Drafts.Unsent(all, new HashSet<string> { "ignored" }, T(10, 0));
        Assert.Equal(["older", "forgot"], unsent.Select(d => d.Id));
    }

    [Fact]
    public void The_review_lists_every_draft_newest_first_ignored_or_not()
    {
        var all = new[] { D("a", T(8, 0)), D("b", T(9, 0), "Sam"), D("c", T(7, 0, day: 1), "Cat") };
        Assert.Equal(["b", "a", "c"], Drafts.ForReview(all).Select(d => d.Id));
    }

    [Fact]
    public void The_review_is_due_once_from_nine_on_a_work_day()
    {
        Assert.False(Drafts.ReviewDue(T(8, 59), Hours, null));
        Assert.True(Drafts.ReviewDue(T(9, 0), Hours, null));
        Assert.True(Drafts.ReviewDue(T(13, 0), Hours, Today.AddDays(-1)));   // PC was off at 9
        Assert.False(Drafts.ReviewDue(T(9, 5), Hours, Today));
        Assert.False(Drafts.ReviewDue(T(16, 0), Hours, null));               // after work
        Assert.False(Drafts.ReviewDue(T(9, 0, day: 19), Hours, null));       // Saturday
    }

    [Fact]
    public void The_end_of_day_check_is_due_from_15_45()
    {
        Assert.False(Drafts.SweepDue(T(15, 44), Hours, null));
        Assert.True(Drafts.SweepDue(T(15, 45), Hours, null));
        Assert.False(Drafts.SweepDue(T(15, 50), Hours, Today));
        Assert.False(Drafts.SweepDue(T(16, 0), Hours, null));
    }

    [Fact]
    public void Ignored_ids_drop_once_the_draft_is_gone()
    {
        var saved = Drafts.SaveIgnored(["sent", "kept"], [D("kept", T(9, 0))]);
        Assert.Equal(["kept"], Drafts.ParseIgnored(saved));
        Assert.Empty(Drafts.ParseIgnored("not json"));
    }

    [Fact]
    public void To_line_names_the_first_and_counts_the_rest()
    {
        Assert.Equal("no one yet", Drafts.ToLine(D("a", T(9, 0))));
        Assert.Equal("Dana Lee", Drafts.ToLine(D("a", T(9, 0), "Dana Lee")));
        Assert.Equal("Dana Lee and 2 more", Drafts.ToLine(D("a", T(9, 0), "Dana Lee", "Sam", "Cat")));
    }
}
