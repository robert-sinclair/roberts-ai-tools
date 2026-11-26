using rNotice.Core.Items;
using rNotice.Core.Store;
using static rNotice.Tests.Make;

namespace rNotice.Tests;

public class TicketQueueTests
{
    private static QueuedTicket T(string number, params Guid[] items) =>
        new(number, $"Case {number}", null, Now, items.Length > 0 ? items : [Guid.NewGuid()]);

    [Fact]
    public void A_new_case_goes_to_the_bottom()
    {
        var q = TicketQueue.Enqueue([T("00038001"), T("00038002")], T("00038003"));
        Assert.Equal(["00038001", "00038002", "00038003"], q.Select(t => t.CaseNumber));
    }

    [Fact]
    public void A_case_already_queued_keeps_its_slot_and_gains_the_item()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var q = TicketQueue.Enqueue([T("00038001", first), T("00038002")], T("00038001", second));

        Assert.Equal(2, q.Count);
        Assert.Equal(0, TicketQueue.IndexOf(q, "00038001"));
        Assert.Equal([first, second], q[0].ItemIds);
    }

    [Fact]
    public void Moving_takes_the_target_slot_and_clamps()
    {
        var q = new[] { T("A"), T("B"), T("C"), T("D") };
        Assert.Equal(["C", "A", "B", "D"], TicketQueue.Move(q, 2, 0).Select(t => t.CaseNumber));
        Assert.Equal(["B", "C", "D", "A"], TicketQueue.Move(q, 0, 99).Select(t => t.CaseNumber));
    }

    [Fact]
    public void Removing_and_a_round_trip()
    {
        var q = TicketQueue.Remove([T("A"), T("B")], "A");
        Assert.Equal("B", TicketQueue.Deserialize(TicketQueue.Serialize(q)).Single().CaseNumber);
        Assert.Empty(TicketQueue.Deserialize("not json"));
    }

    [Fact]
    public void An_enqueued_item_is_closed_with_no_plan_and_names_its_case()
    {
        var planned = Item(stage: Stage.Planned) with { PlannedStartUtc = Now.AddHours(1), PlannedMinutes = 30 };
        var enqueued = TicketQueue.MarkEnqueued(planned, "00038079", Now);

        Assert.Equal(Stage.Done, enqueued.Stage);
        Assert.Equal("00038079", enqueued.EnqueuedCase);
        Assert.Null(enqueued.PlannedStartUtc);
        Assert.False(enqueued.IsOpen);
    }

    [Fact]
    public void The_store_keeps_the_enqueued_case()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rnotice-test-{Guid.NewGuid():N}.db");
        try
        {
            using (var store = new ItemStore(path, new DpapiFieldProtector()))
            {
                var item = TicketQueue.MarkEnqueued(Item(), "00038079", Now);
                store.Save(item, Now);
                Assert.Equal("00038079", store.Get(item.Id)!.EnqueuedCase);
            }
        }
        finally
        {
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
    }
}

public class TicketStatusTests
{
    private static QueuedTicket T(string number, TicketStatus status = TicketStatus.NotStarted) =>
        new(number, $"Case {number}", null, Make.Now, [Guid.NewGuid()], status);

    [Fact]
    public void A_queue_saved_before_statuses_reads_as_not_started()
    {
        var old = """[{"CaseNumber":"00038079","Title":"t","CaseUrl":null,"AddedUtc":"2026-11-24T15:16:40+00:00","ItemIds":[]}]""";
        Assert.Equal(TicketStatus.NotStarted, TicketQueue.Deserialize(old).Single().Status);
    }

    [Fact]
    public void Setting_a_status_keeps_the_order()
    {
        var q = TicketQueue.SetStatus([T("A"), T("B"), T("C")], "B", TicketStatus.Started, Make.Now);
        Assert.Equal(["A", "B", "C"], q.Select(t => t.CaseNumber));
        Assert.Equal(TicketStatus.Started, q[1].Status);
        Assert.Equal(TicketStatus.Started, TicketQueue.Deserialize(TicketQueue.Serialize(q))[1].Status);
    }

    [Fact]
    public void Queuing_again_keeps_started_but_reopens_complete()
    {
        Assert.Equal(TicketStatus.Started, TicketQueue.Enqueue([T("A", TicketStatus.Started)], T("A"))[0].Status);
        Assert.Equal(TicketStatus.NotStarted, TicketQueue.Enqueue([T("A", TicketStatus.Complete)], T("A"))[0].Status);
    }
}

public class TicketCleanUpTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static QueuedTicket T(string number, TicketStatus status = TicketStatus.NotStarted, DateTimeOffset? completed = null) =>
        new(number, $"Case {number}", null, Noon, [Guid.NewGuid()], status, completed);

    [Fact]
    public void Complete_records_when_and_reopening_clears_it()
    {
        var q = TicketQueue.SetStatus([T("A")], "A", TicketStatus.Complete, Noon);
        Assert.Equal(Noon, q[0].CompletedUtc);
        Assert.Null(TicketQueue.SetStatus(q, "A", TicketStatus.Started, Noon)[0].CompletedUtc);
    }

    [Fact]
    public void Next_day_clear_keeps_todays_and_removes_earlier_days()
    {
        var q = new[] { T("A"), T("B", TicketStatus.Complete, Noon.AddHours(-1)), T("C", TicketStatus.Complete, Noon.AddDays(-1)) };

        var cleaned = TicketQueue.CleanUp(q, Noon, TimeZoneInfo.Utc, immediately: false)!;

        Assert.Equal(["A", "B"], cleaned.Select(t => t.CaseNumber));
    }

    [Fact]
    public void Immediate_clear_removes_every_complete_ticket()
    {
        var q = new[] { T("A", TicketStatus.Started), T("B", TicketStatus.Complete, Noon) };
        Assert.Equal(["A"], TicketQueue.CleanUp(q, Noon, TimeZoneInfo.Utc, immediately: true)!.Select(t => t.CaseNumber));
    }

    [Fact]
    public void Nothing_to_clear_returns_null_and_an_untimed_complete_goes_tomorrow()
    {
        Assert.Null(TicketQueue.CleanUp([T("A"), T("B", TicketStatus.Complete, Noon)], Noon, TimeZoneInfo.Utc, false));

        var stamped = TicketQueue.CleanUp([T("B", TicketStatus.Complete)], Noon, TimeZoneInfo.Utc, false)!;
        Assert.Equal(Noon, stamped.Single().CompletedUtc);
        Assert.Empty(TicketQueue.CleanUp(stamped, Noon.AddDays(1), TimeZoneInfo.Utc, false)!);
    }

    [Fact]
    public void Cleared_tickets_go_to_the_top_of_the_completed_list_once_each()
    {
        var earlier = new[] { T("A", TicketStatus.Complete, Noon.AddDays(-3)), T("B", TicketStatus.Complete, Noon.AddDays(-2)) };

        var list = TicketQueue.AddCompleted(earlier, [T("C", TicketStatus.Complete, Noon.AddHours(-2)), T("A", TicketStatus.Complete, Noon)], Noon);

        Assert.Equal(["A", "C", "B"], list.Select(t => t.CaseNumber));
    }

    [Fact]
    public void Completed_list_is_capped_and_untimed_tickets_are_stamped()
    {
        var many = Enumerable.Range(0, TicketQueue.CompletedKept).Select(i => T($"X{i}", TicketStatus.Complete, Noon.AddDays(-1))).ToList();

        var list = TicketQueue.AddCompleted(many, [T("N", TicketStatus.Complete)], Noon);

        Assert.Equal(TicketQueue.CompletedKept, list.Count);
        Assert.Equal("N", list[0].CaseNumber);
        Assert.Equal(Noon, list[0].CompletedUtc);
    }

    [Fact]
    public void Plan_draft_is_a_new_task_titled_with_the_case()
    {
        var linked = T("00035693") with { Title = "Login fails", CaseUrl = "https://example.my.salesforce.com/500x" };
        var draft = TicketQueue.PlanDraft(linked, Noon);
        Assert.Equal("Case 00035693 - Login fails", draft.Title);
        Assert.Equal(linked.CaseUrl, draft.CaseUrl);
        Assert.Equal(Source.Created, draft.Source);

        var named = T("00035693") with { Title = "RE: Case 00035693 login fails" };
        Assert.Equal("RE: Case 00035693 login fails", TicketQueue.PlanDraft(named, Noon).Title);
    }

    [Fact]
    public void Copy_text_is_one_ticket_per_line()
    {
        Assert.Equal("A - Case A\r\nB - Case B", TicketQueue.CopyText([T("A"), T("B")]));
    }
}
