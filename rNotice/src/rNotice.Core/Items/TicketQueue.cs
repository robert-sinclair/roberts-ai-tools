using System.Text.Json;

namespace rNotice.Core.Items;

/// <summary>
/// One ticket in the queue: a Salesforce case number, in the order you'll work them. Holds the
/// rNotice items (mails, chats) that were queued for it, so a second mail about the same case
/// joins the entry rather than adding another.
/// </summary>
public sealed record QueuedTicket(string CaseNumber, string Title, string? CaseUrl, DateTimeOffset AddedUtc, IReadOnlyList<Guid> ItemIds,
    TicketStatus Status = TicketStatus.NotStarted);

/// <summary>Where you are with a queued ticket. Set from the queue strip's right-click menu.</summary>
public enum TicketStatus { NotStarted, Started, Complete }

/// <summary>
/// The ticket queue (phase 1, 2026-11-24): an ordered list of case numbers, one entry per case,
/// built from Intake and Planned items that mention a case. Nothing goes to Salesforce. Pure:
/// the window rearranges a copy, and the host saves it.
/// </summary>
public static class TicketQueue
{
    /// <summary>The 0-based slot of the case, or -1.</summary>
    public static int IndexOf(IReadOnlyList<QueuedTicket> queue, string caseNumber)
    {
        for (var i = 0; i < queue.Count; i++)
            if (queue[i].CaseNumber == caseNumber) return i;
        return -1;
    }

    /// <summary>
    /// A ticket added: a new case goes to the bottom, not started; a case already queued keeps
    /// its slot and status and gains the item, except that a complete one is not started again.
    /// </summary>
    public static List<QueuedTicket> Enqueue(IReadOnlyList<QueuedTicket> queue, QueuedTicket ticket)
    {
        var list = queue.ToList();
        var at = IndexOf(list, ticket.CaseNumber);
        if (at < 0)
        {
            list.Add(ticket);
            return list;
        }
        var existing = list[at];
        list[at] = existing with
        {
            ItemIds = existing.ItemIds.Concat(ticket.ItemIds).Distinct().ToList(),
            CaseUrl = string.IsNullOrEmpty(existing.CaseUrl) ? ticket.CaseUrl : existing.CaseUrl,
            // New mail on a case you'd finished: it's back to do.
            Status = existing.Status == TicketStatus.Complete ? TicketStatus.NotStarted : existing.Status
        };
        return list;
    }

    /// <summary>The entry at <paramref name="from"/> moved to slot <paramref name="to"/> (both clamped).</summary>
    public static List<QueuedTicket> Move(IReadOnlyList<QueuedTicket> queue, int from, int to)
    {
        var list = queue.ToList();
        if (from < 0 || from >= list.Count) return list;
        to = Math.Clamp(to, 0, list.Count - 1);
        var entry = list[from];
        list.RemoveAt(from);
        list.Insert(to, entry);
        return list;
    }

    /// <summary>The ticket's status changed; its slot stays.</summary>
    public static List<QueuedTicket> SetStatus(IReadOnlyList<QueuedTicket> queue, string caseNumber, TicketStatus status) =>
        queue.Select(t => t.CaseNumber == caseNumber ? t with { Status = status } : t).ToList();

    public static List<QueuedTicket> Remove(IReadOnlyList<QueuedTicket> queue, string caseNumber) =>
        queue.Where(t => t.CaseNumber != caseNumber).ToList();

    /// <summary>
    /// The item once queued: closed, like Done, and marked with the case it was queued under, so
    /// the Done tab can say "Enqueued". Its planned time goes, and with it any Outlook event.
    /// </summary>
    public static Item MarkEnqueued(Item item, string caseNumber, DateTimeOffset nowUtc) => item.StopWork(nowUtc) with
    {
        Stage = Stage.Done,
        EnqueuedCase = caseNumber,
        PlannedStartUtc = null,
        PlannedMinutes = null,
        FireAtUtc = null,
        SnoozedUntilUtc = null
    };

    public static string Serialize(IReadOnlyList<QueuedTicket> queue) => JsonSerializer.Serialize(queue);

    public static List<QueuedTicket> Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<QueuedTicket>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
