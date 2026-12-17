using rNotice.Core.Graph;
using rNotice.Core.Rules;

namespace rNotice.Agent;

/// <summary>
/// The unsent email check (0.16.0, option C of the review, Robert 2026-12-17). Drafts are read
/// fresh each time they're shown: in the work report's window whenever it comes up, in the 09:00
/// review (every draft, ignored ones too) and in the 15:45 check. Only the draft ids you ignore
/// are kept; subjects and names are held in memory while a window shows them. Read-only: rNotice
/// never sends, edits or deletes a draft.
/// </summary>
internal sealed partial class AgentHost
{
    private const string DraftsIgnoredKey = "drafts.ignored";
    private const string DraftsReviewedKey = "drafts.reviewedOn";
    private const string DraftsSweptKey = "drafts.sweptOn";
    private const int MaxDrafts = 50;

    private DraftsWindow? _draftsWindow;
    private bool _draftsReading;
    private string _draftsLast = "Not read yet";
    private DateTimeOffset _nextDraftsTry;

    public bool DraftCheckEnabled => _settings.DraftCheckEnabled;

    /// <summary>Dev view → Check Outlook drafts.</summary>
    public void SetDraftCheck(bool on)
    {
        var updated = _settings with { DraftCheckEnabled = on };
        if (!updated.Save()) return;
        _settings = updated;
        if (!on) _draftsWindow?.Close();
        Log.Info(on ? "Unsent email check on" : "Unsent email check off");
    }

    public IReadOnlySet<string> IgnoredDrafts => Drafts.ParseIgnored(_store.GetState(DraftsIgnoredKey));

    public void IgnoreDraft(string id, bool ignore)
    {
        var ignored = Drafts.ParseIgnored(_store.GetState(DraftsIgnoredKey));
        if (ignore ? !ignored.Add(id) : !ignored.Remove(id)) return;
        _store.SetState(DraftsIgnoredKey, Drafts.SaveIgnored(ignored));
        Log.Info(ignore ? "Drafts: ignored one" : "Drafts: stopped ignoring one");
    }

    /// <summary>Drafts, read now. Null if the read failed (logged; the window just shows none).</summary>
    public async Task<IReadOnlyList<Draft>?> ReadDraftsAsync()
    {
        if (!_settings.DraftCheckEnabled || !_settings.MailEnabled) return null;
        _draftsReading = true;
        try
        {
            var drafts = await _mail.GetDraftsAsync(MaxDrafts, CancellationToken.None);
            // Ignored ids for drafts that were sent or deleted are dropped.
            _store.SetState(DraftsIgnoredKey, Drafts.SaveIgnored(Drafts.ParseIgnored(_store.GetState(DraftsIgnoredKey)), drafts));
            _draftsLast = $"{DateTime.Now:HH:mm:ss}  {drafts.Count} draft(s)";
            return drafts;
        }
        catch (Exception ex)
        {
            _draftsLast = $"{DateTime.Now:HH:mm:ss}  failed: {Describe(ex)}";
            Log.Error("Drafts: read failed", ex);
            return null;
        }
        finally
        {
            _draftsReading = false;
        }
    }

    /// <summary>The forgotten ones, for the work report's window.</summary>
    public async Task<IReadOnlyList<Draft>> UnsentDraftsAsync() =>
        await ReadDraftsAsync() is { } all ? Drafts.Unsent(all, IgnoredDrafts, DateTimeOffset.UtcNow) : [];

    private void TickDrafts(DateTimeOffset now)
    {
        if (!_settings.DraftCheckEnabled || !_settings.MailEnabled || _draftsReading || _draftsWindow is not null) return;
        var hours = _settings.ToWorkHours();
        var today = Drafts.Today(now, hours.Zone);

        // Marked shown only once the drafts were read: a failed read is tried again next minute.
        if (now < _nextDraftsTry) return;
        _nextDraftsTry = now + TimeSpan.FromMinutes(1);
        if (Drafts.ReviewDue(now, hours, LastShown(DraftsReviewedKey)))
            _ = ShowAndMark(review: true, DraftsReviewedKey);
        else if (Drafts.SweepDue(now, hours, LastShown(DraftsSweptKey)))
            _ = ShowAndMark(review: false, DraftsSweptKey);

        async Task ShowAndMark(bool review, string key)
        {
            if (await ShowDraftsAsync(review)) _store.SetState(key, today.ToString("O"));
        }
    }

    private DateOnly? LastShown(string key) => DateOnly.TryParse(_store.GetState(key), out var day) ? day : null;

    /// <summary>
    /// The 09:00 review (every draft) or the 15:45 check (unsent ones). With nothing to list,
    /// nothing pops up. Dev view → Review drafts now shows the review at once.
    /// </summary>
    public async Task<bool> ShowDraftsAsync(bool review)
    {
        if (await ReadDraftsAsync() is not { } all) return false;
        var list = review ? Drafts.ForReview(all) : Drafts.Unsent(all, IgnoredDrafts, DateTimeOffset.UtcNow);
        Log.Info($"Drafts: {(review ? "morning review" : "end-of-day check")}, {list.Count} to show");
        if (list.Count == 0) return true;

        _draftsWindow?.Close();
        _draftsWindow = new DraftsWindow(this, list, review);
        _draftsWindow.Closed += (_, _) => _draftsWindow = null;
        _draftsWindow.Show();
        return true;
    }

    private DevTimer DraftsDevTimer() => new("Drafts", null, _draftsReading,
        (_settings.DraftCheckEnabled ? "with the work report, 09:00 review, 15:45 check · " : "off · ") +
        $"{IgnoredDrafts.Count} ignored · {_draftsLast}", _draftsLast.Contains("failed"));
}
