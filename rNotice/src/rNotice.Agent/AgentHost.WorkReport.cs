using System.Globalization;
using rNotice.Core.Graph;
using rNotice.Core.Items;
using rNotice.Core.Rules;
using rNotice.Core.Scheduling;
using rNotice.Core.Sources;

namespace rNotice.Agent;

/// <summary>
/// The work report (P2.7, Robert 2026-12-08): at :29 and :59 in work hours, a small window asks
/// what you worked on in the half hour that's ending, with what the calendar and rNotice
/// suggest. In a meeting with others where Teams shows you in the call, it isn't asked: the
/// slot is logged as attended. Rows go to work-report.xlsx in the workbook folder; until a
/// write succeeds they wait in the store, encrypted. Off by default.
/// </summary>
internal sealed partial class AgentHost
{
    private const string ReportSinceKey = "workReport.since";
    private const string ReportHandledKey = "workReport.handled";
    private const string ReportPendingKey = "workReport.pending";

    private static readonly TimeSpan ReportLater = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReportRetry = TimeSpan.FromMinutes(2);
    // A slot's mark counts as "now" for this long: presence is checked only then.
    private static readonly TimeSpan ReportMarkWindow = TimeSpan.FromMinutes(2);

    private ReportWorkbookClient _report = null!;
    private WorkReportWindow? _reportWindow;
    private HashSet<ReportSlot> _reportAsked = [];
    private DateTimeOffset _reportLaterUntil;
    private DateTimeOffset _nextReportFlush;
    private bool _reportFlushing;
    private string? _reportFileId;
    private string _reportLast = "Nothing written yet";

    public bool WorkReportEnabled => _settings.WorkReportEnabled;
    public string WorkReportPath => _report.DisplayPath;
    public int WorkReportWaiting => WorkReport.ParsePending(_store.GetState(ReportPendingKey)).Count;
    public TimeZoneInfo ReportZone => _settings.ToWorkHours().Zone;

    /// <summary>Tray → Work report every 30 min. Turning it on asks only about slots from now on.</summary>
    public void SetWorkReport(bool on)
    {
        var updated = _settings with { WorkReportEnabled = on };
        if (!updated.Save()) return;
        _settings = updated;
        var now = DateTimeOffset.UtcNow;
        if (on)
        {
            _store.SetState(ReportSinceKey, now.ToString("o", CultureInfo.InvariantCulture));
            _nextReportFlush = now;   // creates the file now, so a sign-in problem shows at once
            Log.Info($"Work report on; first ask at {(WorkReport.NextMark(now, _settings.ToWorkHours()) is { } m ? Display.Time(m) : "the next work day")}");
        }
        else
        {
            _reportWindow?.Close();
            Log.Info("Work report off");
        }
        Changed?.Invoke();
    }

    private DateTimeOffset ReportSince =>
        DateTimeOffset.TryParse(_store.GetState(ReportSinceKey), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since)
            ? since : DateTimeOffset.MaxValue;

    private void TickWorkReport(DateTimeOffset now)
    {
        // Rows waiting are written even once it's turned off: they were logged.
        if (now >= _nextReportFlush && !_reportFlushing &&
            (_settings.WorkReportEnabled || WorkReportWaiting > 0)) _ = FlushReportAsync();
        if (!_settings.WorkReportEnabled) return;

        if (WorkReport.IsDayOff(now, _meetingEvents)) return;
        var hours = _settings.ToWorkHours();
        var handled = WorkReport.ParseHandled(_store.GetState(ReportHandledKey));
        var due = WorkReport.Due(now, hours, ReportSince, handled);
        if (due.Count == 0) return;

        var ask = new List<ReportSlot>();
        foreach (var slot in due)
        {
            switch (InMeeting(slot, now))
            {
                case (TakeoverCheck.InACall, { } meeting):
                    LogReport([(slot, $"Attended: {meeting.Subject.Trim()}", WorkReport.MeetingAuto)]);
                    Log.Info($"Work report: {Slot(slot)} logged as attended ({meeting.Subject}): Teams shows you in the call");
                    break;
                case (TakeoverCheck.Wait, _):
                    break;   // a fresh presence reading is a few seconds off
                default:
                    ask.Add(slot);
                    break;
            }
        }

        if (ask.Count == 0 || now < _reportLaterUntil) return;
        if (_reportWindow is not null && _reportAsked.SetEquals(ask)) return;   // already showing these
        if (_reportWindow is null)
        {
            _reportWindow = new WorkReportWindow(this);
            _reportWindow.Closed += (_, _) => { _reportWindow = null; _reportAsked.Clear(); };
        }
        Log.Info($"Work report: asking about {string.Join(", ", ask.Select(Slot))}");
        _reportAsked = ask.ToHashSet();
        _reportWindow.Ask(ask.Select(s => (s, Suggest(s, now))).ToList());
    }

    /// <summary>
    /// For the slot whose mark is now: the meeting with others that ran all of it, and whether
    /// Teams has you in the call. Presence is read once a minute while a meeting is under way
    /// (step 11); this only looks at the last reading, so nothing new is read for it. A missed
    /// earlier slot is always asked: presence then can't be known.
    /// </summary>
    private (TakeoverCheck Check, CalendarEvent? Meeting) InMeeting(ReportSlot slot, DateTimeOffset now)
    {
        if (!_settings.PresenceEnabled || _me is not { } me || now - slot.MarkUtc > ReportMarkWindow) return (TakeoverCheck.Show, null);
        if (WorkReport.MeetingCovering(slot, _meetingEvents.Where(e => e.HasOthers(me.Address))) is not { } meeting)
            return (TakeoverCheck.Show, null);

        if (_lastActivityUtc is not { } read || now - read > PresenceFresh)
            return now - slot.MarkUtc < PresenceMaxWait ? (TakeoverCheck.Wait, meeting) : (TakeoverCheck.Show, meeting);
        return Presence.IsInACall(_lastActivity) ? (TakeoverCheck.InACall, meeting) : (TakeoverCheck.Show, meeting);
    }

    /// <summary>What the calendar and rNotice say the slot went on.</summary>
    private IReadOnlyList<ReportSuggestion> Suggest(ReportSlot slot, DateTimeOffset now)
    {
        var titles = _store.List().ToDictionary(i => i.Id, i => i.Title);
        var worked = _store.WorkedBlocks(slot.StartUtc, slot.EndUtc)
            .Where(b => titles.ContainsKey(b.ItemId))
            .Select(b => (titles[b.ItemId], b.StartUtc, b.EndUtc));
        var planned = _store.List()
            .Where(i => i.Source != Source.Calendar && i.PlannedStartUtc is { } s && s < slot.EndUtc &&
                        s.AddMinutes(i.PlannedMinutes ?? _settings.PlanMinutes) > slot.StartUtc)
            .Select(i => (i.Title, i.PlannedStartUtc!.Value, i.PlannedStartUtc!.Value.AddMinutes(i.PlannedMinutes ?? _settings.PlanMinutes)));
        var working = WorkReport.WorkingToday(_store.List(Stage.Intake, Stage.Planned), now, _settings.ToWorkHours().Zone);
        return WorkReport.Suggestions(slot, _meetingEvents, worked.Concat(planned), working, now);
    }

    /// <summary>
    /// Dev view → Test work report: the question for the half hour now is in, at once, whether
    /// the report is on or not and whatever the time. Its rows are real (they go to the
    /// spreadsheet, Source "Test"), but the half hour isn't marked answered, so the real
    /// question at :29 or :59 still comes. Later and closing just close it.
    /// </summary>
    public void TestWorkReport()
    {
        var now = DateTimeOffset.UtcNow;
        var slot = WorkReport.CurrentSlot(now, _settings.ToWorkHours().Zone);
        Log.Info($"Work report: test question for {Slot(slot)}");
        new WorkReportWindow(this, test: true).Ask([(slot, Suggest(slot, now))]);
    }

    /// <summary>A test window's Log: rows written as Source "Test"; nothing marked answered.</summary>
    public void LogTestReport(IReadOnlyList<(ReportSlot Slot, string Work)> lines)
    {
        var now = DateTimeOffset.UtcNow;
        var pending = WorkReport.ParsePending(_store.GetState(ReportPendingKey));
        pending.AddRange(lines.Where(l => !string.IsNullOrWhiteSpace(l.Work))
            .Select(l => new ReportRow(l.Slot.StartUtc, l.Slot.EndUtc, l.Work.Trim(), WorkReport.Test, now)));
        _store.SetState(ReportPendingKey, WorkReport.SavePending(pending));
        _nextReportFlush = now;
    }

    /// <summary>From the window: these slots, with what you wrote. An empty line is skipped.</summary>
    public void LogReport(IReadOnlyList<(ReportSlot Slot, string Work, string Source)> lines)
    {
        var now = DateTimeOffset.UtcNow;
        var handled = WorkReport.ParseHandled(_store.GetState(ReportHandledKey));
        var pending = WorkReport.ParsePending(_store.GetState(ReportPendingKey));
        foreach (var (slot, work, source) in lines)
        {
            handled.Add(slot.StartUtc);
            if (!string.IsNullOrWhiteSpace(work)) pending.Add(new ReportRow(slot.StartUtc, slot.EndUtc, work.Trim(), source, now));
        }
        _store.SetState(ReportHandledKey, WorkReport.SaveHandled(handled, now));
        _store.SetState(ReportPendingKey, WorkReport.SavePending(pending));
        _nextReportFlush = now;
    }

    /// <summary>From the window: ask again in ten minutes.</summary>
    public void ReportLaterPressed()
    {
        _reportLaterUntil = DateTimeOffset.UtcNow + ReportLater;
        Log.Info($"Work report: later, at {Display.Time(_reportLaterUntil)}");
    }

    private async Task FlushReportAsync()
    {
        _reportFlushing = true;
        try
        {
            _reportFileId ??= await _report.GetFileIdAsync(CancellationToken.None);
            if (_reportFileId is null)
            {
                Log.Info($"No work report at {_report.DisplayPath}; creating it");
                _reportFileId = await _report.CreateAsync(CancellationToken.None);
                _tray.Notify("Work report created", $"rNotice created {_report.DisplayPath} in your OneDrive.");
            }

            var pending = WorkReport.ParsePending(_store.GetState(ReportPendingKey));
            if (pending.Count > 0)
            {
                var zone = _settings.ToWorkHours().Zone;
                await _report.AddRowsAsync(_reportFileId, pending.Select(r => WorkReport.Cells(r, zone)).ToList(), CancellationToken.None);
                // Rows logged while this was writing stay for the next flush.
                var now = WorkReport.ParsePending(_store.GetState(ReportPendingKey));
                _store.SetState(ReportPendingKey, WorkReport.SavePending(now.Where(r => !pending.Contains(r))));
                _reportLast = $"{DateTime.Now:HH:mm:ss}  wrote {pending.Count} row(s)";
                Log.Info($"Work report: wrote {pending.Count} row(s) to {_report.DisplayPath}");
            }
            _nextReportFlush = DateTimeOffset.MaxValue;   // until something is logged
        }
        catch (Exception ex)
        {
            if (ex is GraphException { IsNotFound: true }) _reportFileId = null;   // deleted or moved: look again
            _reportLast = $"{DateTime.Now:HH:mm:ss}  failed: {Describe(ex)}";
            _nextReportFlush = DateTimeOffset.UtcNow + ReportRetry;
            Log.Error($"Work report write failed; retry in {ReportRetry.TotalMinutes:0} min", ex);
        }
        finally
        {
            _reportFlushing = false;
            Changed?.Invoke();
        }
    }

    private DevTimer ReportDevTimer(DateTimeOffset now)
    {
        var waiting = WorkReportWaiting;
        return new DevTimer("Work report",
            _settings.WorkReportEnabled ? WorkReport.NextMark(now, _settings.ToWorkHours()) : null, _reportFlushing,
            (_settings.WorkReportEnabled ? $"at :29 and :59 · " : "off · ") + $"{waiting} row(s) waiting · {_reportLast}",
            waiting > 0 && _nextReportFlush != DateTimeOffset.MaxValue && _nextReportFlush > now);
    }

    public string Slot(ReportSlot slot)
    {
        var zone = _settings.ToWorkHours().Zone;
        return $"{TimeZoneInfo.ConvertTime(slot.StartUtc, zone):HH:mm}–{TimeZoneInfo.ConvertTime(slot.EndUtc, zone):HH:mm}";
    }
}
