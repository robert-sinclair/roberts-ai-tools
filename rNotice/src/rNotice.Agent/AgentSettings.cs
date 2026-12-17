using System.Text.Json;
using System.Text.Json.Serialization;
using rNotice.Core.Items;
using rNotice.Core.Rules;
using rNotice.Core.Scheduling;

namespace rNotice.Agent;

public sealed record QuietHoursSetting(TimeOnly Start, TimeOnly End);

/// <summary>
/// The hours you plan work into. <see cref="TimeZone"/> is a Windows zone id; the default,
/// "Canada Central Standard Time", is UTC-6 all year with no daylight saving.
/// </summary>
public sealed record WorkHoursSetting(TimeOnly Start, TimeOnly End, string TimeZone, IReadOnlyList<DayOfWeek> Days);

/// <summary>
/// <c>%LOCALAPPDATA%\rNotice\settings.json</c>. Written with defaults on first run so every
/// setting is visible and editable. Read at startup; restart the agent after editing.
/// </summary>
public sealed record AgentSettings
{
    public string WorkbookFolder { get; init; } = "efficiency";
    public string WorkbookFile { get; init; } = "rNotice.xlsx";

    /// <summary>
    /// The work report (P2.7): at :29 and :59 in work hours, ask what you worked on and add it
    /// to <see cref="WorkReportFile"/> in the workbook folder. Off by default; tray → Work report
    /// every 30 min switches it.
    /// </summary>
    public bool WorkReportEnabled { get; init; }
    public string WorkReportFile { get; init; } = "work-report.xlsx";

    /// <summary>
    /// The unsent email check (0.16.0): drafts you forgot to send, in the work report's window,
    /// a 09:00 review of every draft and a 15:45 check. Reads draft subjects, recipients and
    /// times, never bodies. Dev view → Check Outlook drafts switches it.
    /// </summary>
    public bool DraftCheckEnabled { get; init; } = true;

    /// <summary>
    /// How often both sources are checked. One interval for both, so "next refresh" means one
    /// thing. Floor of 30 seconds — never tighten polling without measuring (SPEC.md, <i>Polling</i>).
    /// Replaces calendarPollSeconds and workbookPollSeconds; old keys in the file are ignored.
    /// </summary>
    public int RefreshSeconds { get; init; } = 60;

    public TimeSpan RefreshInterval => TimeSpan.FromSeconds(Math.Max(30, RefreshSeconds));

    /// <summary>Read the inbox. Off means no mail calls at all.</summary>
    public bool MailEnabled { get; init; } = true;

    /// <summary>
    /// While a meeting is under way and not marked joined, read your own Teams presence once a
    /// minute; a call means you joined. Off means no presence calls at all.
    /// </summary>
    public bool PresenceEnabled { get; init; } = true;

    /// <summary>Read Teams chats. Off means no Teams calls at all.</summary>
    public bool TeamsEnabled { get; init; } = true;

    /// <summary>
    /// For a chat rNotice hasn't read before — first run, or one you've just picked — how far
    /// back it reads. Older messages never enter the queue; these come in quietly.
    /// </summary>
    public int TeamsBackfillHours { get; init; } = 24;

    /// <summary>
    /// On the first sync, or after Graph drops the delta token, how far back the inbox is read.
    /// Older mail never enters the queue.
    /// </summary>
    public int MailBackfillDays { get; init; } = 3;

    /// <summary>How far back Sent Items is read to know which threads you've sent in.</summary>
    public int ReplyLookbackDays { get; init; } = 60;
    public int RetentionDays { get; init; } = 30;
    public int SnoozeMinutes { get; init; } = 15;
    public int TakeoverGraceSeconds { get; init; } = 300;

    /// <summary>How dark the takeover dims every monitor: 0.1 (barely) to 0.9 (nearly black).</summary>
    public double TakeoverDim { get; init; } = 0.45;

    /// <summary>How soon a started meeting with others you haven't joined takes over again.</summary>
    public int NotJoinedRepeatSeconds { get; init; } = 60;

    /// <summary>
    /// How a planned task interrupts at its time: Takeover (dim every monitor, window on top),
    /// Alert (window only) or Toast. Never quieter than the item's own classification.
    /// </summary>
    public Interrupt PlanInterrupt { get; init; } = Interrupt.Takeover;

    /// <summary>
    /// How long the takeover ignores clicks after it appears, so a click already on its way
    /// can't act on something you never saw.
    /// </summary>
    public int ArmingDelayMs { get; init; } = 750;

    /// <summary>Local time. Null for none. Meeting alerts ignore it.</summary>
    public QuietHoursSetting? QuietHours { get; init; }

    /// <summary>Null until the first run decides. The first run turns it on.</summary>
    public bool? StartWithWindows { get; init; }

    public RulesOptions Rules { get; init; } = new();

    /// <summary>When planning suggests times, they fall inside these hours and end by the close.</summary>
    public WorkHoursSetting WorkHours { get; init; } = new(
        new TimeOnly(8, 0), new TimeOnly(16, 0), "Canada Central Standard Time",
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday]);

    /// <summary>
    /// Keep rNotice's windows out of screenshots, recordings and screen shares. On by default:
    /// a meeting alert can name a client. Tray → Hide from screen capture switches it.
    /// </summary>
    public bool HideFromCapture { get; init; } = true;

    /// <summary>
    /// Your Salesforce org's internal (Lightning) address. Case links in mail are rewritten to
    /// open here, not on the customer portal.
    /// </summary>
    public string SalesforceUrl { get; init; } = "https://bravurasecurity.lightning.force.com";

    /// <summary>Your Jira site. Ticket links are built from it, never taken from the routine.</summary>
    public string JiraUrl { get; init; } = "https://bravura-security.atlassian.net";

    /// <summary>
    /// The tickets the Jira tab lists, as JQL. Any project or filter works; the tab orders by
    /// priority then age itself, so an ORDER BY here is ignored for display.
    /// </summary>
    public string JiraJql { get; init; } = "project = SAASK AND statusCategory != Done";

    /// <summary>Whether the Plan dialog's "Put it on my Outlook calendar" starts ticked.</summary>
    public bool PromoteByDefault { get; init; } = true;

    /// <summary>
    /// For a plan on your Outlook calendar, how many minutes before the start rNotice alerts.
    /// Outlook's own reminder fires at the start, so the two never land together.
    /// </summary>
    public int PlanAlertLeadMinutes { get; init; } = 5;

    /// <summary>The duration the Plan dialog starts on.</summary>
    public int PlanMinutes { get; init; } = 30;

    public WorkHours ToWorkHours()
    {
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(WorkHours.TimeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            Log.Warn($"Unknown work-hours time zone '{WorkHours.TimeZone}'; using this PC's zone");
            zone = TimeZoneInfo.Local;
        }
        return new WorkHours(WorkHours.Start, WorkHours.End, zone, WorkHours.Days.ToHashSet());
    }

    /// <summary>
    /// The file existed but couldn't be read. Saving is refused while this is set: the defaults
    /// in memory would overwrite whatever the user had, typo and all.
    /// </summary>
    [JsonIgnore]
    public bool LoadFailed { get; init; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }   // "Monday", not 1
    };

    public SchedulerOptions ToSchedulerOptions() => new()
    {
        TakeoverGraceSeconds = TakeoverGraceSeconds,
        NotJoinedRepeatSeconds = NotJoinedRepeatSeconds,
        QuietHours = QuietHours is { } q ? new QuietHours(q.Start, q.End, TimeZoneInfo.Local) : null,
        PopupLeadSeconds = Rules.TakeoverLeadSeconds
    };

    /// <summary>
    /// A broken file is logged and replaced in memory by defaults — never overwritten, so a
    /// typo doesn't cost the rest of the user's edits.
    /// </summary>
    public static AgentSettings Load()
    {
        try
        {
            if (File.Exists(Paths.Settings))
            {
                var loaded = JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(Paths.Settings), Json) ?? new();
                // Write it straight back, so settings added since the file was made appear in it
                // with their defaults, where they can be seen and edited.
                loaded.Save();
                return loaded;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Could not read {Paths.Settings}; using defaults until it is fixed", ex);
            return new AgentSettings { StartWithWindows = false, LoadFailed = true };
        }

        var defaults = new AgentSettings();
        defaults.Save();
        return defaults;
    }

    /// <summary>Returns false if nothing was written.</summary>
    public bool Save()
    {
        if (LoadFailed)
        {
            Log.Warn($"Not saving {Paths.Settings}: it failed to load, and saving would replace it with defaults");
            return false;
        }

        try
        {
            Directory.CreateDirectory(Paths.Root);
            File.WriteAllText(Paths.Settings, JsonSerializer.Serialize(this, Json));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not write {Paths.Settings}", ex);
            return false;
        }
    }
}
