using rNotice.Core.Items;
using rNotice.Core.Scheduling;
using rNotice.Core.Sources;

namespace rNotice.Tests;

public class WorkReportTests
{
    // Canada Central Standard Time is UTC−6 all year: 08:00 local is 14:00 UTC.
    private static readonly TimeZoneInfo Cst = TimeZoneInfo.FindSystemTimeZoneById("Canada Central Standard Time");
    private static readonly WorkHours Hours = new(new TimeOnly(8, 0), new TimeOnly(16, 0), Cst,
        new HashSet<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday });

    /// <summary>Tuesday 8 December 2026, local time.</summary>
    private static DateTimeOffset T(int h, int m = 0, int s = 0, int day = 8) => new DateTimeOffset(2026, 12, day, h, m, s, TimeSpan.FromHours(-6)).ToUniversalTime();

    private static ReportSlot Slot(int h, int m) => new(T(h, m), T(h, m) + WorkReport.SlotLength);

    private static CalendarEvent Meeting(string subject, DateTimeOffset start, int minutes) =>
        new("evt-" + subject, subject, start, start.AddMinutes(minutes), false, false, ShowAs.Busy, []);

    [Fact]
    public void A_slot_is_due_at_29_and_59_not_before()
    {
        var since = T(7);
        Assert.Empty(WorkReport.Due(T(8, 28, 59), Hours, since, new HashSet<DateTimeOffset>()));
        Assert.Equal([Slot(8, 0)], WorkReport.Due(T(8, 29), Hours, since, new HashSet<DateTimeOffset>()));
        Assert.Equal([Slot(8, 0), Slot(8, 30)], WorkReport.Due(T(8, 59), Hours, since, new HashSet<DateTimeOffset>()));
    }

    [Fact]
    public void Handled_slots_and_slots_before_it_was_turned_on_are_not_asked()
    {
        var due = WorkReport.Due(T(10, 0), Hours, T(9, 10), new HashSet<DateTimeOffset> { T(9, 30) });
        Assert.Equal([Slot(9, 0)], due);
    }

    [Fact]
    public void Outside_work_hours_and_on_weekends_nothing_is_asked()
    {
        Assert.Empty(WorkReport.Due(T(7, 59), Hours, T(0), new HashSet<DateTimeOffset>()));
        // The last slot is 15:30–16:00, asked at 15:59. Nothing after.
        Assert.Equal(Slot(15, 30), WorkReport.Due(T(17, 0), Hours, T(15, 0), new HashSet<DateTimeOffset>()).Last());
        Assert.Empty(WorkReport.Due(T(10, 0, day: 12), Hours, T(0, day: 12), new HashSet<DateTimeOffset>()));   // Saturday
        Assert.Null(WorkReport.NextMark(T(10, 0, day: 12), Hours));
    }

    [Fact]
    public void The_current_slot_is_the_half_hour_now_is_in()
    {
        Assert.Equal(Slot(9, 30), WorkReport.CurrentSlot(T(9, 47), Cst));
        Assert.Equal(Slot(9, 0), WorkReport.CurrentSlot(T(9, 0), Cst));
        Assert.Equal(Slot(19, 30), WorkReport.CurrentSlot(T(19, 59, 59), Cst));   // outside work hours too
    }

    [Fact]
    public void An_all_day_out_of_office_is_a_day_off()
    {
        var oof = new CalendarEvent("oof", "Vacation", T(0), T(0, day: 9), true, false, ShowAs.Oof, []);
        Assert.True(WorkReport.IsDayOff(T(10, 0), [oof]));
        Assert.False(WorkReport.IsDayOff(T(10, 0, day: 9), [oof]));
        Assert.False(WorkReport.IsDayOff(T(10, 0), [oof with { ShowAs = ShowAs.Busy }]));
    }

    [Fact]
    public void Earlier_days_are_dropped()
    {
        var due = WorkReport.Due(T(8, 29, day: 9), Hours, T(7, day: 8), new HashSet<DateTimeOffset>());
        Assert.Equal([new ReportSlot(T(8, 0, day: 9), T(8, 30, day: 9))], due);
    }

    [Fact]
    public void Next_mark_is_the_coming_29_or_59()
    {
        Assert.Equal(T(8, 29), WorkReport.NextMark(T(7, 0), Hours));
        Assert.Equal(T(10, 59), WorkReport.NextMark(T(10, 29), Hours));
        Assert.Null(WorkReport.NextMark(T(15, 59), Hours));
    }

    [Fact]
    public void Suggestions_are_past_tense_and_most_time_first()
    {
        var slot = Slot(9, 30);
        var meetings = new[] { Meeting("Standup", T(9, 30), 15), Meeting("Too short", T(9, 58), 30) };
        var tasks = new[] { ("Case 00038038 - Login fails", T(9, 45), T(10, 30)) };
        var found = WorkReport.Suggestions(slot, meetings, tasks, null, T(9, 59));

        Assert.Equal(["Attended: Standup", "Worked on: Case 00038038 - Login fails"], found.Select(f => f.Text));
        Assert.Equal("Attended: Standup; worked on: Case 00038038 - Login fails", WorkReport.DefaultText(found));
    }

    [Fact]
    public void The_task_being_worked_on_is_suggested_for_the_slot_ending_now()
    {
        var working = Make.Item() with { Title = "Ticket review", WorkStartedUtc = T(9, 0) };
        var found = WorkReport.Suggestions(Slot(9, 30), [], [], working, T(9, 59));
        Assert.Equal("Worked on: Ticket review", WorkReport.DefaultText(found));
        Assert.Equal("", WorkReport.DefaultText(WorkReport.Suggestions(Slot(9, 30), [], [], null, T(9, 59))));
    }

    [Fact]
    public void Only_a_task_started_today_is_suggested_the_latest_first()
    {
        var oldCase = Make.Item() with { Title = "Customer replied: Case 00038028", WorkStartedUtc = T(14, 28, day: 7) };
        var morning = Make.Item() with { Title = "00038817", WorkStartedUtc = T(8, 0) };
        var later = Make.Item() with { Title = "HE Build", WorkStartedUtc = T(8, 29) };

        Assert.Equal(later, WorkReport.WorkingToday([oldCase, morning, later], T(9, 0), Cst));
        Assert.Null(WorkReport.WorkingToday([oldCase], T(9, 0), Cst));
    }

    [Fact]
    public void A_forgotten_session_stops_with_the_work_day_and_keeps_time_to_its_check_in()
    {
        var item = Make.Item() with { WorkStartedUtc = T(14, 28, day: 7), FireAtUtc = T(15, 0, day: 7) };
        Assert.Null(Scheduler.StaleSessionEnd(item, T(15, 59, day: 7), Hours, 30));       // still the work day
        Assert.Equal(T(15, 0, day: 7), Scheduler.StaleSessionEnd(item, T(16, 0, day: 7), Hours, 30));
        Assert.Equal(T(15, 0, day: 7), Scheduler.StaleSessionEnd(item, T(9, 0), Hours, 30));   // a week on

        // Still working past the end of the day: runs to that check-in, then stops there.
        var late = item with { FireAtUtc = T(16, 50, day: 7) };
        Assert.Null(Scheduler.StaleSessionEnd(late, T(16, 30, day: 7), Hours, 30));
        Assert.Equal(T(16, 50, day: 7), Scheduler.StaleSessionEnd(late, T(16, 50, day: 7), Hours, 30));

        // Evening work stops at midnight, not straight away.
        var evening = Make.Item() with { WorkStartedUtc = T(19, 0, day: 7), FireAtUtc = T(19, 30, day: 7) };
        Assert.Null(Scheduler.StaleSessionEnd(evening, T(23, 0, day: 7), Hours, 30));
        Assert.Equal(T(19, 30, day: 7), Scheduler.StaleSessionEnd(evening, T(0, 1), Hours, 30));

        Assert.Null(Scheduler.StaleSessionEnd(Make.Item(), T(9, 0), Hours, 30));           // not working
    }

    [Fact]
    public void A_meeting_covering_the_slot_is_the_one_you_would_be_in()
    {
        var hour = Meeting("Weekly sync", T(9, 0), 60);
        Assert.Equal(hour, WorkReport.MeetingCovering(Slot(9, 0), [hour]));
        Assert.Equal(hour, WorkReport.MeetingCovering(Slot(9, 30), [hour]));
        Assert.Null(WorkReport.MeetingCovering(Slot(9, 0), [Meeting("Late start", T(9, 10), 50)]));
        Assert.Null(WorkReport.MeetingCovering(Slot(9, 0), [hour, Meeting("Overlap", T(8, 30), 60)]));
    }

    [Fact]
    public void Cells_are_local_and_utc_with_the_case()
    {
        var row = new ReportRow(T(9, 30), T(10, 0), "Worked on: case 00038038", WorkReport.Typed, T(9, 59, 30));
        Assert.Equal(
            new object[] { "2026-12-08", "09:30", "10:00", "2026-12-08T15:30Z", 30, "Worked on: case 00038038", "00038038", "Typed", "2026-12-08T15:59:30Z" },
            WorkReport.Cells(row, Cst));
        Assert.Equal(WorkReport.Headers.Length, WorkReport.Cells(row, Cst).Length);
    }

    [Fact]
    public void Saved_state_round_trips_and_forgets_old_slots()
    {
        var handled = WorkReport.ParseHandled(WorkReport.SaveHandled([T(9, 0), T(9, 0, day: 6)], T(10, 0)));
        Assert.Equal([T(9, 0)], handled);
        var rows = new[] { new ReportRow(T(9, 0), T(9, 30), "x", WorkReport.Suggested, T(9, 29)) };
        Assert.Equal(rows, WorkReport.ParsePending(WorkReport.SavePending(rows)));
        Assert.Empty(WorkReport.ParsePending("not json"));
    }
}
