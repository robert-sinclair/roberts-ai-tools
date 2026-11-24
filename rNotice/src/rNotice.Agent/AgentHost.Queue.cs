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

    /// <summary>From the queue strip's right-click menu: not started, started or complete.</summary>
    public void SetTicketStatus(string caseNumber, TicketStatus status)
    {
        var queue = TicketQueueList;
        if (TicketQueue.IndexOf(queue, caseNumber) < 0) return;
        _store.SetState(TicketQueueKey, TicketQueue.Serialize(TicketQueue.SetStatus(queue, caseNumber, status)));
        Log.Info($"Ticket queue: case {caseNumber} {Display.TicketStatusLabel(status).ToLowerInvariant()}");
        Changed?.Invoke();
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
