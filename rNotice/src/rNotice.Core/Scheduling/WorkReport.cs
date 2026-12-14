using System.Globalization;
using System.Text.Json;
using rNotice.Core.Items;
using rNotice.Core.Rules;
using rNotice.Core.Sources;

namespace rNotice.Core.Scheduling;

/// <summary>A half hour to report on, 09:00–09:30 and so on.</summary>
public sealed record ReportSlot(DateTimeOffset StartUtc, DateTimeOffset EndUtc)
{
    /// <summary>When it's asked about: a minute before it ends, at :29 or :59.</summary>
    public DateTimeOffset MarkUtc => EndUtc - WorkReport.MarkBefore;
}

/// <summary>One line of the report, as written to the spreadsheet.</summary>
public sealed record ReportRow(DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Work, string Source, DateTimeOffset LoggedUtc);

/// <summary>Something that took up part of a slot, as a suggestion: "Attended: Weekly sync".</summary>
public sealed record ReportSuggestion(string Text, DateTimeOffset StartUtc, TimeSpan Overlap);

/// <summary>
/// The work report (P2.7): every half hour, what you worked on, in the past tense. The rules
/// live here; the timer, the window and the spreadsheet are the agent's.
/// </summary>
public static class WorkReport
{
    public static readonly TimeSpan SlotLength = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MarkBefore = TimeSpan.FromMinutes(1);
    /// <summary>A thing that touches a slot for less than this isn't suggested for it.</summary>
    public static readonly TimeSpan MinOverlap = TimeSpan.FromMinutes(5);

    public const string Typed = "Typed";
    public const string Suggested = "Suggested";
    public const string MeetingAuto = "Meeting (auto)";

    /// <summary>
    /// Today's slots whose mark has passed, inside work hours, from <paramref name="sinceUtc"/>
    /// (when the report was turned on) and not yet handled. Earlier days are dropped.
    /// </summary>
    public static IReadOnlyList<ReportSlot> Due(DateTimeOffset nowUtc, WorkHours hours, DateTimeOffset sinceUtc,
        IReadOnlySet<DateTimeOffset> handled)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, hours.Zone).DateTime;
        var day = DateOnly.FromDateTime(local);
        if (!hours.Days.Contains(day.DayOfWeek)) return [];

        var slots = new List<ReportSlot>();
        var start = day.ToDateTime(hours.Start);
        var end = hours.EndOn(day);
        for (var s = start; s + SlotLength <= end; s += SlotLength)
        {
            var slot = new ReportSlot(Utc(s, hours.Zone), Utc(s + SlotLength, hours.Zone));
            if (slot.MarkUtc > nowUtc) break;
            if (slot.EndUtc <= sinceUtc || handled.Contains(slot.StartUtc)) continue;
            slots.Add(slot);
        }
        return slots;
    }

    /// <summary>The half hour now is in, local :00 or :30 to the next, whatever the work hours.</summary>
    public static ReportSlot CurrentSlot(DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        var start = local.Date.AddHours(local.Hour).AddMinutes(local.Minute < 30 ? 0 : 30);
        return new ReportSlot(Utc(start, zone), Utc(start + SlotLength, zone));
    }

    public const string Test = "Test";

    /// <summary>An all-day Out of office event covers the moment: a day off, so nothing is asked.</summary>
    public static bool IsDayOff(DateTimeOffset nowUtc, IEnumerable<CalendarEvent> events) =>
        events.Any(e => e.IsAllDay && !e.IsCancelled && e.ShowAs == ShowAs.Oof && e.StartUtc <= nowUtc && nowUtc < e.EndUtc);

    /// <summary>The next mark from now, inside work hours, or null if none is left today.</summary>
    public static DateTimeOffset? NextMark(DateTimeOffset nowUtc, WorkHours hours)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, hours.Zone).DateTime;
        var day = DateOnly.FromDateTime(local);
        if (!hours.Days.Contains(day.DayOfWeek)) return null;
        var end = hours.EndOn(day);
        for (var s = day.ToDateTime(hours.Start); s + SlotLength <= end; s += SlotLength)
            if (Utc(s + SlotLength, hours.Zone) - MarkBefore > nowUtc) return Utc(s + SlotLength, hours.Zone) - MarkBefore;
        return null;
    }

    private static DateTimeOffset Utc(DateTime local, TimeZoneInfo zone) =>
        new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();

    /// <summary>
    /// What a slot was spent on, most time first: meetings ("Attended: …"), the time you logged
    /// working on tasks, and tasks planned in it ("Worked on: …"). Each counts if it took at
    /// least <see cref="MinOverlap"/>. The task you're working on now is added last for the
    /// slot that's ending, if nothing else names it.
    /// </summary>
    public static IReadOnlyList<ReportSuggestion> Suggestions(ReportSlot slot, IEnumerable<CalendarEvent> meetings,
        IEnumerable<(string Title, DateTimeOffset StartUtc, DateTimeOffset EndUtc)> tasks, Item? workingNow, DateTimeOffset nowUtc)
    {
        var found = new List<ReportSuggestion>();
        foreach (var e in meetings.Where(e => !e.IsAllDay && !e.IsCancelled && e.ShowAs != ShowAs.Free))
            if (Overlap(slot, e.StartUtc, e.EndUtc) is var o && o >= MinOverlap)
                found.Add(new ReportSuggestion($"Attended: {e.Subject.Trim()}", e.StartUtc, o));
        foreach (var t in tasks)
            if (Overlap(slot, t.StartUtc, t.EndUtc) is var o && o >= MinOverlap)
                found.Add(new ReportSuggestion($"Worked on: {t.Title.Trim()}", t.StartUtc, o));

        // The same task can come twice (planned and worked): keep its larger share.
        var list = found.GroupBy(f => f.Text, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(f => f.Overlap).First())
            .OrderByDescending(f => f.Overlap).ThenBy(f => f.StartUtc)
            .ToList();

        if (workingNow is { } w && slot.StartUtc <= nowUtc && nowUtc < slot.EndUtc + SlotLength &&
            !list.Any(s => s.Text.Equals($"Worked on: {w.Title.Trim()}", StringComparison.OrdinalIgnoreCase)))
            list.Add(new ReportSuggestion($"Worked on: {w.Title.Trim()}", w.WorkStartedUtc ?? nowUtc, TimeSpan.Zero));
        return list;
    }

    /// <summary>
    /// The task to suggest as "working on now": the one you started most recently, and only if
    /// you started it today (local). A session left running from an earlier day isn't today's work.
    /// </summary>
    public static Item? WorkingToday(IEnumerable<Item> items, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        var today = TimeZoneInfo.ConvertTime(nowUtc, zone).Date;
        return items.Where(i => i.WorkStartedUtc is { } s && TimeZoneInfo.ConvertTime(s, zone).Date == today)
                    .OrderByDescending(i => i.WorkStartedUtc)
                    .FirstOrDefault();
    }

    /// <summary>
    /// The text a slot starts with: its top two suggestions, in the order they happened, on one
    /// line. "Attended: Standup; worked on: Case 00038038 - Login fails". Empty with none.
    /// </summary>
    public static string DefaultText(IReadOnlyList<ReportSuggestion> suggestions)
    {
        var top = suggestions.Take(2).OrderBy(s => s.StartUtc).Select(s => s.Text).ToList();
        if (top.Count < 2) return top.FirstOrDefault() ?? "";
        return top[0] + "; " + char.ToLowerInvariant(top[1][0]) + top[1][1..];
    }

    private static TimeSpan Overlap(ReportSlot slot, DateTimeOffset start, DateTimeOffset end)
    {
        var from = start > slot.StartUtc ? start : slot.StartUtc;
        var to = end < slot.EndUtc ? end : slot.EndUtc;
        return to > from ? to - from : TimeSpan.Zero;
    }

    /// <summary>
    /// The meeting with others that has run the whole slot, the one you'd be in at the mark.
    /// Null if none, or more than one (presence can't say which).
    /// </summary>
    public static CalendarEvent? MeetingCovering(ReportSlot slot, IEnumerable<CalendarEvent> meetingsWithOthers) =>
        meetingsWithOthers.Where(e => !e.IsAllDay && !e.IsCancelled && e.StartUtc <= slot.StartUtc && e.EndUtc >= slot.MarkUtc)
            .ToList() is [var only] ? only : null;

    /// <summary>The Case column: a case number named in the text, or empty.</summary>
    public static string CaseOf(string work) => CaseLinks.FindAnyCaseNumber(work) ?? "";

    public static readonly string[] Headers = ["Date", "From", "To", "From UTC", "Minutes", "Work", "Case", "Source", "Logged UTC"];

    /// <summary>A row's cells, in <see cref="Headers"/> order. Times as text, local and UTC.</summary>
    public static object[] Cells(ReportRow row, TimeZoneInfo zone)
    {
        var from = TimeZoneInfo.ConvertTime(row.StartUtc, zone);
        var to = TimeZoneInfo.ConvertTime(row.EndUtc, zone);
        return
        [
            from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            from.ToString("HH:mm", CultureInfo.InvariantCulture),
            to.ToString("HH:mm", CultureInfo.InvariantCulture),
            row.StartUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture),
            (int)Math.Round((row.EndUtc - row.StartUtc).TotalMinutes),
            row.Work,
            CaseOf(row.Work),
            row.Source,
            row.LoggedUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ];
    }

    // ── Saved state: the slots handled today, and rows waiting to be written ────────────────

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static HashSet<DateTimeOffset> ParseHandled(string? json)
    {
        try { return json is null ? [] : JsonSerializer.Deserialize<List<DateTimeOffset>>(json, Json)?.ToHashSet() ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Only slots from the last day are kept: earlier ones can never be due again.</summary>
    public static string SaveHandled(IEnumerable<DateTimeOffset> handled, DateTimeOffset nowUtc) =>
        JsonSerializer.Serialize(handled.Where(h => nowUtc - h < TimeSpan.FromDays(1)).OrderBy(h => h).ToList(), Json);

    public static List<ReportRow> ParsePending(string? json)
    {
        try { return json is null ? [] : JsonSerializer.Deserialize<List<ReportRow>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static string SavePending(IEnumerable<ReportRow> rows) => JsonSerializer.Serialize(rows.ToList(), Json);
}
