using System.Windows;
using rNotice.Core.Items;

namespace rNotice.Agent;

/// <summary>
/// The ticket queue, phase 1 (Robert, 2026-11-24): an ordered list of Salesforce case numbers,
/// built from mails and chats that mention a case. Q on such an item opens the queue with the
/// ticket added at the bottom, or, if its case is already queued, with that entry shown. You
/// drag it into place and press Enqueue. The item then leaves Intake and shows in Done as
/// "Enqueued". Kept in the store's state, encrypted. Nothing goes to Salesforce.
/// </summary>
internal sealed partial class AgentHost
{
    private const string TicketQueueKey = "ticketQueue";
    private const string ClearCompletedKey = "ticketQueue.clearCompletedImmediately";
    private const string CompletedTicketsKey = "ticketQueue.completed";

    /// <summary>Tickets cleared from the queue, newest first: the Completed tickets tab.</summary>
    public IReadOnlyList<QueuedTicket> CompletedTickets => TicketQueue.Deserialize(_store.GetState(CompletedTicketsKey));

    /// <summary>Taken off the Completed tickets tab (Remove, or Del).</summary>
    public void RemoveCompletedTickets(IReadOnlyCollection<string> caseNumbers)
    {
        var kept = CompletedTickets.Where(t => !caseNumbers.Contains(t.CaseNumber)).ToList();
        _store.SetState(CompletedTicketsKey, TicketQueue.Serialize(kept));
        Log.Info($"Completed tickets: removed {caseNumbers.Count}");
        Changed?.Invoke();
    }

    /// <summary>
    /// Dev view toggle: complete tickets leave the queue at once, or (the default) on the first
    /// refresh of the next day.
    /// </summary>
    public bool ClearCompletedImmediately
    {
        get => _store.GetState(ClearCompletedKey) == "true";
        set
        {
            _store.SetState(ClearCompletedKey, value ? "true" : null);
            Log.Info($"Ticket queue: complete tickets clear {(value ? "immediately" : "the next day")}");
            CleanUpTicketQueue(DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Takes complete tickets out of the queue, as <see cref="ClearCompletedImmediately"/> says.
    /// Runs after every refresh, and when a ticket is marked complete.
    /// </summary>
    private void CleanUpTicketQueue(DateTimeOffset now)
    {
        var queue = TicketQueueList;
        if (TicketQueue.CleanUp(queue, now, TimeZoneInfo.Local, ClearCompletedImmediately) is not { } cleaned) return;
        _store.SetState(TicketQueueKey, TicketQueue.Serialize(cleaned));
        var cleared = queue.Where(t => TicketQueue.IndexOf(cleaned, t.CaseNumber) < 0).ToList();
        if (cleared.Count > 0)
        {
            _store.SetState(CompletedTicketsKey, TicketQueue.Serialize(TicketQueue.AddCompleted(CompletedTickets, cleared, now)));
            Log.Info($"Ticket queue: moved {cleared.Count} complete ticket(s) to Completed tickets");
        }
        Changed?.Invoke();
    }

    public IReadOnlyList<QueuedTicket> TicketQueueList => TicketQueue.Deserialize(_store.GetState(TicketQueueKey));

    /// <summary>The case number an item mentions, as the queue window shows it.</summary>
    public static string? CaseNumberOf(Item item) => new ItemView(item).CaseNumber;

    /// <summary>An open mail, chat or task that mentions a case can be queued.</summary>
    public static bool CanQueueTicket(Item item) =>
        item.IsOpen && item.Source != Source.Calendar && item.Source != Source.Group && CaseNumberOf(item) is not null;

    /// <summary>
    /// Opens the queue. With an item that mentions a case: in "enqueue" mode, the ticket added or
    /// its existing entry shown. Otherwise just the queue, to reorder or tidy.
    /// </summary>
    public void OpenTicketQueue(Guid? itemId, Window? owner)
    {
        var item = itemId is { } id ? _store.Get(id) : null;
        QueuedTicket? pending = null;
        if (item is not null && CanQueueTicket(item) && CaseNumberOf(item) is { } number)
            pending = new QueuedTicket(number, item.Title, string.IsNullOrEmpty(item.CaseUrl) ? null : item.CaseUrl,
                DateTimeOffset.UtcNow, [item.Id]);

        var window = new TicketQueueWindow(this, TicketQueueList, pending);
        if (owner is { IsVisible: true })
        {
            window.Owner = owner;
            window.Topmost = owner.Topmost;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            window.Topmost = true;
        }
        window.ShowDialog();
    }

    /// <summary>
    /// Plan (P, or the menu) on a queued ticket: a new task for it, through the ordinary Plan
    /// dialog. Cancelling there saves nothing. The ticket keeps its slot and status.
    /// </summary>
    public bool PlanTicket(string caseNumber, Window? owner)
    {
        if (TicketQueueList.FirstOrDefault(t => t.CaseNumber == caseNumber) is not { } ticket) return false;
        var now = DateTimeOffset.UtcNow;
        var draft = TicketQueue.PlanDraft(ticket, now);
        if (string.IsNullOrEmpty(draft.CaseUrl)) draft = draft with { CaseUrl = CaseUrlFor(draft, now) };

        if (ShowPlanDialog(draft, except: Guid.Empty, owner) is not { } dialog) return false;
        draft = Retitled(draft, dialog);

        _store.Save(draft.Plan(dialog.StartUtc, dialog.StartUtc is null ? null : dialog.Minutes,
            dialog.Promote, dialog.Promote ? _settings.PlanAlertLeadMinutes : 0), now);
        Log.Info(dialog.StartUtc is { } start
            ? $"Ticket queue: case {caseNumber} planned for {Display.Time(start)}, {dialog.Minutes} min"
            : $"Ticket queue: case {caseNumber} planned with no time");
        Changed?.Invoke();
        _ = PromoteAsync();
        return true;
    }

    /// <summary>From the queue strip's right-click menu: not started, started or complete.</summary>
    public void SetTicketStatus(string caseNumber, TicketStatus status)
    {
        var queue = TicketQueueList;
        if (TicketQueue.IndexOf(queue, caseNumber) < 0) return;
        var now = DateTimeOffset.UtcNow;
        _store.SetState(TicketQueueKey, TicketQueue.Serialize(TicketQueue.SetStatus(queue, caseNumber, status, now)));
        Log.Info($"Ticket queue: case {caseNumber} {Display.TicketStatusLabel(status).ToLowerInvariant()}");
        Changed?.Invoke();
        if (status == TicketStatus.Complete && ClearCompletedImmediately) CleanUpTicketQueue(now);
    }

    /// <summary>
    /// Saves the queue as the window left it. With <paramref name="enqueued"/>: that ticket's
    /// item is marked Enqueued, whether the case was new or already in the queue.
    /// </summary>
    public void SaveTicketQueue(IReadOnlyList<QueuedTicket> queue, QueuedTicket? enqueued)
    {
        var now = DateTimeOffset.UtcNow;
        _store.SetState(TicketQueueKey, TicketQueue.Serialize(queue));
        if (enqueued is not null)
        {
            var slot = TicketQueue.IndexOf(queue, enqueued.CaseNumber) + 1;
            foreach (var id in enqueued.ItemIds)
                Update(id, i => TicketQueue.MarkEnqueued(i, enqueued.CaseNumber, now));
            Log.Info($"Ticket queue: case {enqueued.CaseNumber} enqueued at #{slot} of {queue.Count}");
        }
        else
            Log.Info($"Ticket queue: saved, {queue.Count} ticket(s)");
        Changed?.Invoke();
    }
}
