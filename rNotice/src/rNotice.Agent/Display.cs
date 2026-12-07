using System.Globalization;
using rNotice.Core.Items;
using rNotice.Core.Routines;
using rNotice.Core.Rules;
using rNotice.Core.Scheduling;

namespace rNotice.Agent;

/// <summary>
/// Display formatting. Stored times are UTC; shown times are local first, UTC beside it, always.
/// </summary>
internal static class Display
{
    /// <summary>A queued ticket's status, as the queue strip and window show it.</summary>
    public static string TicketStatusLabel(rNotice.Core.Items.TicketStatus status) => status switch
    {
        rNotice.Core.Items.TicketStatus.Started => "Started",
        rNotice.Core.Items.TicketStatus.Complete => "Complete",
        _ => "Not started"
    };

    /// <summary>"25 min", "1 h", "1 h 05 min".</summary>
    public static string Duration(TimeSpan t)
    {
        var minutes = (int)Math.Round(t.TotalMinutes);
        return minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60:00} min";
    }

    public static string Time(DateTimeOffset utc)
    {
        var local = utc.ToLocalTime();
        var day = local.Date == DateTime.Today ? "" : local.ToString("ddd d MMM ", CultureInfo.InvariantCulture);
        return $"{day}{local:HH:mm} · {utc.UtcDateTime:HH:mm} UTC";
    }

    public static string Relative(DateTimeOffset utc, DateTimeOffset now)
    {
        var d = utc - now;
        var abs = d.Duration();
        var text = abs.TotalMinutes < 1 ? "now"
            : abs.TotalMinutes < 60 ? $"{(int)abs.TotalMinutes} min"
            : abs.TotalHours < 24 ? $"{abs.TotalHours:0.#} h"
            : $"{(int)abs.TotalDays} d";
        return text == "now" ? text : d > TimeSpan.Zero ? $"in {text}" : $"{text} ago";
    }

    /// <summary>The one line that says when an item matters.</summary>
    public static string When(Item item)
    {
        var now = DateTimeOffset.UtcNow;
        var when = item.DueUtc is { } due
            ? $"{(item.Source == Source.Calendar ? "Starts" : "Due")} {Time(due)} ({Relative(due, now)})"
            : $"Received {Time(item.ReceivedUtc)}";

        return item.PlannedStartUtc is { } planned
            ? $"Planned {Time(planned)} ({Relative(planned, now)}) · {when}"
            : when;
    }

    /// <summary>Group header: Today, Tomorrow, Yesterday, else "Fri 24 Oct".</summary>
    public static string DayLabel(DateOnly day)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return (day.DayNumber - today.DayNumber) switch
        {
            0 => "Today",
            1 => "Tomorrow",
            -1 => "Yesterday",
            _ => day.ToString("ddd d MMM", CultureInfo.InvariantCulture)
        };
    }

    public static string SourceLabel(Source s) => s switch
    {
        Source.Workbook => "Task",
        Source.FollowUp => "Follow up",
        Source.Created => "Created",
        Source.Jira => "Jira",
        Source.Calendar => "Meeting",
        Source.Mail => "Email",
        Source.Teams => "Chat",
        Source.Group => "Group",
        _ => s.ToString()
    };

    /// <summary>
    /// <c>@yourdomain.com</c>, once sign-in has said who you are. Colleagues' addresses move to
    /// the end of the line.
    /// </summary>
    public static string? MyDomain { get; set; }
}

public enum CalendarKind
{
    /// <summary>A meeting rNotice tracks: select it, act on it.</summary>
    Meeting,

    /// <summary>A task you planned with rNotice.</summary>
    Task,

    /// <summary>A task or meeting you've marked done: its block stays, in purple with a tick, as a record.</summary>
    Done,

    /// <summary>Time spent in a block before its plan moved on. Grey, like done.</summary>
    Worked,

    /// <summary>A meeting rNotice doesn't track — blocklisted, done or dismissed. Busy time, nothing more.</summary>
    Busy
}

/// <summary>One block on the Planned calendar.</summary>
public sealed record CalendarEntry(Item? Item, string Title, DateTimeOffset StartUtc, DateTimeOffset EndUtc, CalendarKind Kind, bool AllDay);

/// <summary>What the windows bind to.</summary>
public sealed class ItemView(Item item) : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public Item Item { get; } = item;

    /// <summary>
    /// "Starts in 45 s", "Starting now", "Started 3 min ago". Read live; <see cref="Tick"/>
    /// tells bindings to re-read it, so a countdown can update without rebuilding the window's
    /// buttons under the user's mouse.
    /// </summary>
    public string Countdown
    {
        get
        {
            if (Item.IsWorking) return "Check-in: your time's up";
            if (PopupStart is not { } start) return "";
            var left = start - DateTimeOffset.UtcNow;
            return left.TotalHours >= 24 ? $"Starts {Display.Time(start)}"
                 : left.TotalMinutes >= 60 ? $"Starts in {(int)left.TotalHours} h {left.Minutes} min"
                 : left.TotalSeconds >= 120 ? $"Starts in {(int)Math.Ceiling(left.TotalMinutes)} min"
                 : left.TotalSeconds > 0 ? $"Starts in {(int)Math.Ceiling(left.TotalSeconds)} s"
                 : left.TotalSeconds > -60 ? "Starting now"
                 : $"Started {(int)-left.TotalMinutes} min ago";
        }
    }

    /// <summary>What the pop-up counts down to: a meeting's start, or a task's planned start.</summary>
    private DateTimeOffset? PopupStart => IsMeeting ? Item.DueUtc : Item.PlannedStartUtc ?? Item.DueUtc;

    /// <summary>
    /// The pop-up's line under the title. A meeting: when, and who organised it. A task: where
    /// it came from, its planned block, and who from.
    /// </summary>
    public string PopupLine
    {
        get
        {
            if (IsMeeting) return MeetingLine;
            var parts = new List<string> { Display.SourceLabel(Item.Source) };
            if (Item.PlannedStartUtc is { } s)
                parts.Add($"{Display.Time(s)} for {Item.PlannedMinutes ?? 30} min" + (Item.PromoteToCalendar ? ", on your Outlook calendar" : ""));
            if (!string.IsNullOrWhiteSpace(Item.From)) parts.Add(Item.From!);
            return string.Join("  ·  ", parts);
        }
    }

    // ── The pop-up's buttons (P2.6): always all there, greyed out with a reason when they don't apply.

    public string JoinTip => HasJoin ? "Opens the Teams call" : "No Teams link: this isn't an online meeting";

    public string WorkTip => CanStartWork
        ? "You're on it: no more pop-ups for it, and a check-in when it should end"
        : Item.IsWorking ? "You're already working on it" : "It's closed";

    public string KeepTip => IsWorking
        ? "Grows the block by this much. Plans it runs into move along."
        : "Only on a check-in, for a task you're working on";

    public bool CanRebook => IsMeeting ? CanRebookMeeting : Item.IsOpen;

    public string RebookTip => IsMeeting
        ? CanRebookMeeting ? "Pick a new time. The meeting moves in Outlook and everyone invited gets the update." : "Only a meeting you organise can be moved"
        : "Opens the Plan window to pick a new time";

    public bool CanSendBack => !IsMeeting && Item.IsOpen;

    public string SendBackTip => IsMeeting
        ? "A meeting stays on the calendar: Rebook moves it"
        : "Unplans it, takes it off your Outlook calendar, and puts it back in Intake";

    public string OpenTip => HasSource ? OpenLabel : "Made in rNotice: there's nothing to open";

    public void Tick()
    {
        PropertyChanged?.Invoke(this, new(nameof(Countdown)));
        PropertyChanged?.Invoke(this, new(nameof(WorkLine)));
    }

    /// <summary>
    /// How long the meeting runs, when rNotice can move it — set by the alert window from the
    /// calendar read. 0 for a meeting somebody else organises, and for anything that isn't one.
    /// </summary>
    public int RebookMinutes { get; init; }

    /// <summary>Only a meeting you organise can be moved: Graph refuses the rest.</summary>
    public bool CanRebookMeeting => IsMeeting && RebookMinutes > 0;

    /// <summary>A meeting's one line: when, both zones, and who organised it.</summary>
    public string MeetingLine => Item.DueUtc is { } start
        ? $"{Display.Time(start)}" + (Item.From is null ? "" : $"  ·  {Item.From}")
        : Item.From ?? "";

    /// <summary>Says where it opens, rather than "open source".</summary>
    public string OpenLabel => Item.Source switch
    {
        Source.Calendar or Source.Mail => "Open in Outlook",
        Source.Workbook => "Open in Excel",
        Source.Teams => "Open in Teams",
        Source.Jira => "Open in Jira",
        _ => "Open"
    };

    public bool CanSnooze => !IsMeeting;

    public bool IsWorking => Item.IsWorking;

    /// <summary>For a working item's check-in: the plan it hands over to, if one is due.</summary>
    public Item? NextUp { get; init; }
    public bool HasNextUp => NextUp is not null;
    public string NextUpLine => NextUp is { PlannedStartUtc: { } s } next ? $"Next up: {next.Title} at {Display.Time(s)}" : "";
    /// <summary>Meetings included: being in one is the clearest case of "I'm on it".</summary>
    public bool CanStartWork => Item.IsOpen && !Item.IsWorking;

    /// <summary>"Working since 11:06 · 25 min", or "worked 1 h 05 min" once it isn't in progress.</summary>
    public string WorkLine
    {
        get
        {
            var worked = Item.Worked(DateTimeOffset.UtcNow);
            if (Item.WorkStartedUtc is { } since)
                return $"Working since {since.ToLocalTime():HH:mm} · {Display.Duration(worked)} so far";
            return worked > TimeSpan.Zero ? $"worked {Display.Duration(worked)}" : "";
        }
    }


    /// <summary>rNotice left a note on it — why a plan came back to Intake, for instance.</summary>
    public bool HasNote => !string.IsNullOrWhiteSpace(Item.Note);

    // A clash note ends with the meeting's name, which is shown as a link to the meeting.
    private int NoteSplit
    {
        get
        {
            if (Item.NoteLink is null || Item.Note is not { } note) return -1;
            var i = note.IndexOf(PlanConflicts.ClashedWith, StringComparison.Ordinal);
            return i < 0 ? -1 : i + PlanConflicts.ClashedWith.Length;
        }
    }

    public bool HasNoteLink => NoteSplit > 0;
    public bool HasPlainNote => HasNote && !HasNoteLink;
    public string NoteLead => HasNoteLink ? Item.Note![..NoteSplit] : Item.Note ?? "";
    public string NoteLinkText => HasNoteLink ? Item.Note![NoteSplit..] : "";

    /// <summary>In the Done tab: "Done", or "Enqueued" for an item put in the ticket queue.</summary>
    public string? StateTag => Item.Stage != Stage.Done ? null : Item.EnqueuedCase is null ? "Done" : "Enqueued";

    public bool HasStateTag => StateTag is not null;

    public bool IsEnqueued => Item.Stage == Stage.Done && Item.EnqueuedCase is not null;

    public string? StateTip => IsEnqueued ? $"In the ticket queue as case {Item.EnqueuedCase}" : null;

    /// <summary>The Salesforce case number in the subject or excerpt, if there is one.</summary>
    public string? CaseNumber => CaseLinks.FindCaseNumber(Item.Title) ?? CaseLinks.FindCaseNumber(Item.Routine?.Description) ??
                                 CaseLinks.FindCaseNumber(Item.Snippet) ??
                                 // A bare number as the whole subject, such as a meeting called "00038033".
                                 (Item.CaseUrl is { Length: > 0 } ? CaseLinks.FindAnyCaseNumber(Item.Title) : null);

    /// <summary>A case number with a Lightning link found for it.</summary>
    public bool HasCaseLink => !string.IsNullOrEmpty(Item.CaseUrl) && CaseNumber is not null;

    // The title split around the case number, so the list can show the number itself as the
    // link — inline, as the detail pane does, without a line of its own.
    private int CaseAt => HasCaseLink ? Item.Title.IndexOf(CaseNumber!, StringComparison.Ordinal) : -1;

    public bool HasCaseInTitle => CaseAt >= 0;

    /// <summary>The pop-up's case button: "Open case 00038038".</summary>
    public string OpenCaseLabel => HasCaseInTitle ? $"Open case {CaseNumber}" : "";
    public bool HasPlainTitle => !HasCaseInTitle;
    public string TitleLead => HasCaseInTitle ? Item.Title[..CaseAt] : Item.Title;
    public string TitleTail => HasCaseInTitle ? Item.Title[(CaseAt + CaseNumber!.Length)..] : "";
    public Guid Id => Item.Id;
    public string Priority => Item.Classification.Priority.ToString();
    public bool IsMeeting => Item.Source == Source.Calendar;

    /// <summary>
    /// What the badge says. Every meeting is P1, so for meetings the badge carries the local
    /// start time instead — the thing that actually tells them apart.
    /// </summary>
    public string Badge => IsMeeting && Item.DueUtc is { } start ? $"{start.ToLocalTime():HH:mm}" : Priority;

    /// <summary>The group this item sits under in the queue.</summary>
    public string Day => Display.DayLabel(QueueOrder.DayOf(Item, TimeZoneInfo.Local));
    public string Title => Item.Title;
    /// <summary>
    /// Who, then when, then the rest:
    /// <c>Email from: Andreea Oncescu - Received 13:32 · 19:32 UTC - andreea.oncescu@… - read in Outlook</c>
    /// for a colleague; <c>Email from: Alice &lt;alice@contoso.com&gt; - Received …</c> for anyone else.
    /// Same shape for every source, so the name is always at the left.
    /// </summary>
    public string Meta
    {
        get
        {
            var (sender, trailing) = Senders.Describe(Item.From, Display.MyDomain);
            var kind = Display.SourceLabel(Item.Source);
            var parts = new List<string> { sender is null ? kind : $"{kind} from: {sender}" };
            if (MeetingState == "joined") parts.Add($"Joined {Display.Time(Item.JoinedUtc!.Value)}");
            else if (MeetingState == "live") parts.Add("In progress, not joined through rNotice");
            parts.Add(Display.When(Item));
            if (Item.CalendarEventId is not null && Item.Source != Source.Calendar) parts.Add("on your Outlook calendar");
            if (trailing is not null) parts.Add(trailing);
            if (Item.IsRead is { } read) parts.Add(read ? "read in Outlook" : "unread");
            if (WorkLine is { Length: > 0 } work) parts.Add(work);
            if (RoutineLine is { Length: > 0 } routine) parts.Add(routine);
            return string.Join("  -  ", parts);
        }
    }

    /// <summary>
    /// For a meeting that has started: "joined" if you clicked Join in rNotice, "live" if not.
    /// Empty before it starts and for anything that isn't a meeting. rNotice can't see a join
    /// made straight from Teams or Outlook, so "live" means "not joined through rNotice".
    /// </summary>
    public string MeetingState =>
        !IsMeeting || Item.DueUtc is not { } start || start > DateTimeOffset.UtcNow ? ""
        : Item.JoinedUtc is null ? "live" : "joined";

    /// <summary>Unread mail is bold in the queue, as in Outlook. Read mail says so.</summary>
    public bool IsUnread => Item.IsRead == false;
    public string Reason => $"{Item.Classification.Priority}/{Item.Classification.Interrupt.ToString().ToLowerInvariant()} — {Item.Classification.Reason}";
    /// <summary>
    /// Where the chat is with the classify routine: "Waiting for routine", "Routine suggests P2
    /// (45%)" when it was too unsure to act on, and so on. Empty when it was never involved.
    /// </summary>
    public string RoutineLine => Item.Routine switch
    {
        null => "",
        { Status: RoutineStatus.Waiting } => "Waiting for routine",
        { Status: RoutineStatus.Sent, SentUtc: { } sent } => $"Routine working since {Display.Time(sent)}",
        { Status: RoutineStatus.Sent } => "Routine working",
        { Status: RoutineStatus.NoAnswer } => "Routine didn't answer",
        { Status: RoutineStatus.Unavailable } => "Routine unavailable",
        { IsSuggestion: true } r => $"Routine suggests {r.Priority} ({r.Confidence}%)",
        var r => $"Routine: {r.Priority} · {r.Confidence}%"
    };

    /// <summary>The routine's description of the task, then the message itself.</summary>
    public string? Snippet => Item.Routine?.Description is { Length: > 0 } description
        ? description + (Item.Snippet is { Length: > 0 } s ? "\n\nLast message:\n" + s : "")
        : Item.Snippet;

    public bool HasSnippet => !string.IsNullOrWhiteSpace(Snippet);
    public bool HasSource => Item.SourceRef is not null;
    public bool HasJoin => Item.JoinUrl is not null;
    public bool CanPlan => Item.Stage == Stage.Intake;
    public bool IsSnoozed => Item.SnoozedUntilUtc > DateTimeOffset.UtcNow;
    public string Snoozed => IsSnoozed ? $"Snoozed until {Display.Time(Item.SnoozedUntilUtc!.Value)}" : "";
}
