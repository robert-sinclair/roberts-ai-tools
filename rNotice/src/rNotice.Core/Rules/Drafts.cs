using System.Text.Json;
using rNotice.Core.Scheduling;

namespace rNotice.Core.Rules;

/// <summary>
/// An Outlook draft as rNotice reads it: subject, who it's to, when it was last edited, and the
/// link to open it. Never the body.
/// </summary>
public sealed record Draft(string Id, string Subject, IReadOnlyList<string> Recipients, DateTimeOffset LastEditedUtc, string? WebLink);

/// <summary>
/// The unsent email check (0.16.0, Robert 2026-12-17, option C of the review): drafts you
/// forgot to send show in the work report's window each time it comes up, any draft can be
/// ignored, and at 09:00 on a work day a review lists every draft, ignored ones included. A last
/// check at 15:45 lists what's still unsent. The rules are here; the reading and the windows are
/// the agent's.
/// </summary>
public static class Drafts
{
    /// <summary>A draft edited more recently than this is probably the one you're typing.</summary>
    public static readonly TimeSpan MinIdle = TimeSpan.FromMinutes(10);
    /// <summary>A draft not touched for longer than this is treated as abandoned.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    public static readonly TimeOnly ReviewAt = new(9, 0);
    /// <summary>The last check comes this long before the end of the work day: 15:45.</summary>
    public static readonly TimeSpan SweepBeforeEnd = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Drafts that look forgotten: addressed to someone, not ignored, left alone for at least
    /// <see cref="MinIdle"/> and edited within <see cref="MaxAge"/>. Oldest first.
    /// </summary>
    public static IReadOnlyList<Draft> Unsent(IEnumerable<Draft> all, IReadOnlySet<string> ignored, DateTimeOffset nowUtc) =>
        all.Where(d => d.Recipients.Count > 0 && !ignored.Contains(d.Id) &&
                       nowUtc - d.LastEditedUtc >= MinIdle && nowUtc - d.LastEditedUtc <= MaxAge)
           .OrderBy(d => d.LastEditedUtc)
           .ToList();

    /// <summary>Every draft for the morning review, newest first. Ignored ones too: it's the review.</summary>
    public static IReadOnlyList<Draft> ForReview(IEnumerable<Draft> all) => all.OrderByDescending(d => d.LastEditedUtc).ToList();

    /// <summary>
    /// The 09:00 review is due: a work day, past 09:00 and before the end of work, and not yet
    /// shown today. A PC that was off at 09:00 gets it at the first chance that morning or afternoon.
    /// </summary>
    public static bool ReviewDue(DateTimeOffset nowUtc, WorkHours hours, DateOnly? lastShown) =>
        DueAt(nowUtc, hours, lastShown, ReviewAt);

    /// <summary>The 15:45 check is due: a work day, in the last 15 minutes of work, not yet shown today.</summary>
    public static bool SweepDue(DateTimeOffset nowUtc, WorkHours hours, DateOnly? lastShown) =>
        DueAt(nowUtc, hours, lastShown, hours.End.Add(-SweepBeforeEnd));

    private static bool DueAt(DateTimeOffset nowUtc, WorkHours hours, DateOnly? lastShown, TimeOnly at)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, hours.Zone).DateTime;
        var day = DateOnly.FromDateTime(local);
        var time = TimeOnly.FromDateTime(local);
        return hours.Days.Contains(day.DayOfWeek) && lastShown != day && time >= at && time < hours.End;
    }

    public static DateOnly Today(DateTimeOffset nowUtc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime);

    /// <summary>"Dana Lee", "Dana Lee and 2 more", or "no one yet".</summary>
    public static string ToLine(Draft draft) => draft.Recipients.Count switch
    {
        0 => "no one yet",
        1 => draft.Recipients[0],
        _ => $"{draft.Recipients[0]} and {draft.Recipients.Count - 1} more"
    };

    // ── Ignored drafts: ids only, nothing else about them is kept ───────────────────────────

    public static HashSet<string> ParseIgnored(string? json)
    {
        try { return json is null ? [] : JsonSerializer.Deserialize<List<string>>(json)?.ToHashSet() ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Drops ids no longer in Drafts (sent or deleted), so the list doesn't grow forever.</summary>
    public static string SaveIgnored(IEnumerable<string> ignored, IEnumerable<Draft>? current = null)
    {
        var ids = current?.Select(d => d.Id).ToHashSet();
        return JsonSerializer.Serialize(ignored.Where(i => ids is null || ids.Contains(i)).Order().ToList());
    }
}
