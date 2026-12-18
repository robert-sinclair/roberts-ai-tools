using System.Windows;
using rNotice.Core.Graph;
using rNotice.Core.Items;
using rNotice.Core.Routines;

namespace rNotice.Agent;

/// <summary>
/// The Jira tab (build step 12). Two ways in:
/// <list type="bullet">
/// <item>directly (0.13.0): your email and a Jira API token, set in Dev view. Read only: an
/// issue search, and a look at your own account when the search finds nothing. Used whenever a token is set.</item>
/// <item>the Jira routine (routines/ROUTINE-JIRA.md): rNotice → routine → OneDrive → rNotice. A routine of
/// its own, so the routine that reads Teams chats never has the Atlassian connector.</item>
/// </list>
/// Either way rNotice asks only when you open the tab on a stale list, or press Refresh: no
/// background polling.
/// </summary>
internal sealed partial class AgentHost
{
    private const string JiraUrlKey = "jiraRoutine.fireUrl";
    private const string JiraTokenKey = "jiraRoutine.token";
    private const string JiraSnapshotKey = "jira.tickets";
    private const string JiraEmailKey = "jira.email";
    private const string JiraApiTokenKey = "jira.apiToken";

    private readonly JiraClient _jiraClient = new(new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
    private bool _jiraFetching;
    private string? _jiraError;

    private static readonly TimeSpan JiraCheckInterval = TimeSpan.FromSeconds(20);

    private (Guid Id, DateTimeOffset SentUtc)? _jiraRequest;
    private DateTimeOffset _nextJiraCheckUtc;
    private bool _jiraChecking;
    private string _jiraLast = "";
    private JiraSnapshot? _jiraSnapshot;
    private bool _jiraLoaded;

    public bool JiraRoutineConfigured => _store.GetState(JiraUrlKey) is not null && _store.GetState(JiraTokenKey) is not null;

    public string? JiraRoutineFireUrl => _store.GetState(JiraUrlKey);

    public string JiraSite => _settings.JiraUrl;

    /// <summary>A Jira API token is set: the tab reads Jira directly, not through the routine.</summary>
    public bool JiraDirect => _store.GetState(JiraEmailKey) is not null && _store.GetState(JiraApiTokenKey) is not null;

    /// <summary>Either way in is set up.</summary>
    public bool JiraConfigured => JiraDirect || JiraRoutineConfigured;

    /// <summary>The email saved with the token; before that, the account you signed in with.</summary>
    public string JiraEmail => _store.GetState(JiraEmailKey) ?? SignedInAs ?? "";

    /// <summary>
    /// Saves your Atlassian email and API token, then reads the filter once to check them.
    /// Returns an error, or null. Kept even when the check fails, so a Jira that's only
    /// unreachable for now doesn't lose them; the error says what Jira answered.
    /// </summary>
    public async Task<string?> SetJiraTokenAsync(string email, string token)
    {
        email = email.Trim();
        token = token.Trim();
        if (!email.Contains('@')) return "Enter the email of your Atlassian account.";
        if (token.Length == 0) return "Paste the API token too.";
        if (!JiraClient.IsSite(_settings.JiraUrl)) return $"The Jira site in settings ('{_settings.JiraUrl}') isn't an Atlassian Cloud address.";

        _store.SetState(JiraEmailKey, email);
        _store.SetState(JiraApiTokenKey, token);
        _jiraClient.Forget();
        Log.Info("Jira: email and API token set");
        Changed?.Invoke();

        await RefreshJiraAsync();
        return _jiraError;
    }

    public void ClearJiraToken()
    {
        _store.SetState(JiraEmailKey, null);
        _store.SetState(JiraApiTokenKey, null);
        _jiraClient.Forget();
        _jiraError = null;
        Log.Info("Jira: email and API token removed");
        Changed?.Invoke();
    }

    /// <summary>One read of the filter, straight from Jira.</summary>
    private async Task RefreshJiraDirectAsync()
    {
        if (_jiraFetching) return;
        if (_store.GetState(JiraEmailKey) is not { } email || _store.GetState(JiraApiTokenKey) is not { } token) return;

        _jiraFetching = true;
        Changed?.Invoke();
        try
        {
            var (tickets, skipped) = await _jiraClient.SearchAsync(_settings.JiraUrl, email, token, _settings.JiraJql, CancellationToken.None);
            _jiraError = null;
            SaveJiraSnapshot(tickets);
            JiraNote($"read {tickets.Count} ticket(s) from Jira" + (skipped > 0 ? $", skipped {skipped} incomplete" : ""));
        }
        catch (Exception ex) when (ex is JiraException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _jiraError = ex is TaskCanceledException ? "Jira didn't answer within 30 seconds." : ex.Message;
            JiraNote($"couldn't read Jira: {_jiraError}");
        }
        finally
        {
            _jiraFetching = false;
        }
        Changed?.Invoke();
    }

    private void SaveJiraSnapshot(IReadOnlyList<JiraTicket> tickets)
    {
        _jiraSnapshot = new JiraSnapshot(DateTimeOffset.UtcNow, _settings.JiraJql, tickets);
        _jiraLoaded = true;
        _store.SetState(JiraSnapshotKey, Jira.Serialize(_jiraSnapshot));
    }

    /// <summary>Sets the Jira routine's API trigger. Returns an error, or null.</summary>
    public string? SetJiraRoutine(string fireUrl, string token)
    {
        fireUrl = fireUrl.Trim();
        token = token.Trim();
        if (!RoutineClient.IsFireUrl(fireUrl)) return "That isn't a routine fire URL (https://api.anthropic.com/v1/claude_code/routines/…/fire).";
        if (token.Length == 0) return "Paste the token too.";
        if (fireUrl == _store.GetState(RoutineUrlKey)) return "That's the classify routine. The Jira routine is a routine of its own.";
        _store.SetState(JiraUrlKey, fireUrl);
        _store.SetState(JiraTokenKey, token);
        Log.Info("Jira routine: fire URL and token set");
        Changed?.Invoke();
        return null;
    }

    public void ClearJiraRoutine()
    {
        _store.SetState(JiraUrlKey, null);
        _store.SetState(JiraTokenKey, null);
        Log.Info("Jira routine: fire URL and token removed");
        Changed?.Invoke();
    }

    /// <summary>The last list the routine sent, kept encrypted in the store so it's there after a restart.</summary>
    public JiraSnapshot? JiraTickets
    {
        get
        {
            if (!_jiraLoaded)
            {
                _jiraSnapshot = Jira.Deserialize(_store.GetState(JiraSnapshotKey));
                _jiraLoaded = true;
            }
            return _jiraSnapshot;
        }
    }

    /// <summary>A read of Jira, or a request to the Jira routine, is under way.</summary>
    public bool JiraAsking => _jiraRequest is not null || _jiraFetching;

    /// <summary>One line for the tab: what's shown, and whether a newer list is coming.</summary>
    public string JiraStatus
    {
        get
        {
            if (!JiraConfigured) return "Not set up: tray → Dev view → Jira.";
            var shown = JiraTickets is { } s
                ? $"{s.Tickets.Count} ticket(s) · {s.Jql} · from {Display.Time(s.FetchedUtc)}"
                : "No list yet";
            if (JiraDirect)
                return _jiraFetching ? $"{shown} · reading Jira…" : _jiraError is { } e ? $"{shown} · {e}" : shown;
            return _jiraRequest is { } r ? $"{shown} · asking the routine since {Display.Time(r.SentUtc)}…" : shown;
        }
    }

    public string JiraLast => _jiraLast;

    /// <summary>The tab was opened: ask for a new list if the one shown is old.</summary>
    public void JiraTabOpened()
    {
        var stale = JiraDirect ? Jira.StaleDirect : Jira.Stale;
        if (JiraTickets is { } s && DateTimeOffset.UtcNow - s.FetchedUtc < stale && s.Jql == _settings.JiraJql) return;
        _ = RefreshJiraAsync();
    }

    /// <summary>
    /// A new list: read straight from Jira when a token is set; otherwise fires the Jira routine,
    /// unless a request is already out or the hourly cap is reached.
    /// </summary>
    public async Task RefreshJiraAsync()
    {
        if (JiraDirect)
        {
            await RefreshJiraDirectAsync();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_jiraRequest is { } out_ && now - out_.SentUtc <= Jira.Timeout) return;
        if (_store.GetState(JiraUrlKey) is not { } fireUrl || _store.GetState(JiraTokenKey) is not { } token) return;
        if (_results is null)
        {
            JiraNote("not signed in yet");
            return;
        }

        while (_routineFires.Count > 0 && now - _routineFires.Peek() >= TimeSpan.FromHours(1)) _routineFires.Dequeue();
        if (_routineFires.Count >= Routine.MaxFiresPerHour)
        {
            JiraNote($"{Routine.MaxFiresPerHour} routine requests in the last hour; try again later");
            return;
        }

        var requestId = Guid.NewGuid();
        _jiraRequest = (requestId, now);
        Changed?.Invoke();
        try
        {
            var fire = await _routineClient.FireAsync(fireUrl, token, Jira.RequestText(requestId, _results.Folder, _settings.JiraJql), CancellationToken.None);
            _routineFires.Enqueue(now);
            _nextJiraCheckUtc = now + JiraCheckInterval;
            JiraNote($"asked {requestId} for '{_settings.JiraJql}' · {fire.SessionUrl}");
        }
        catch (Exception ex) when (ex is RoutineException or HttpRequestException or TaskCanceledException)
        {
            _jiraRequest = null;
            JiraNote($"couldn't ask: {ex.Message}");
        }
        Changed?.Invoke();
    }

    /// <summary>Every <see cref="JiraCheckInterval"/> while a request is out: look for its result file.</summary>
    private void TickJira(DateTimeOffset now)
    {
        if (_jiraRequest is not { } request || _jiraChecking || now < _nextJiraCheckUtc) return;
        if (now - request.SentUtc > Jira.Timeout)
        {
            _jiraRequest = null;
            JiraNote($"no answer to {request.Id} after {Jira.Timeout.TotalMinutes:0} min");
            Changed?.Invoke();
            return;
        }
        _nextJiraCheckUtc = now + JiraCheckInterval;
        _ = CheckJiraAsync(request.Id);
    }

    private async Task CheckJiraAsync(Guid requestId)
    {
        _jiraChecking = true;
        var ct = CancellationToken.None;
        try
        {
            var file = (await _results.ListJsonAsync(ct)).FirstOrDefault(f => Routine.RequestIdOf(f.Name) == requestId);
            if (file is null) return;

            string json;
            try { json = await _results.ReadAsync(file.Id, ct); }
            catch (System.Text.Json.JsonException) { json = ""; }
            ApplyJira(requestId, json);
            try { await _results.DeleteAsync(file.Id, ct); }
            catch (GraphException ex) when (ex.IsNotFound) { }
        }
        catch (GraphException ex) when (ex.IsNotFound) { }
        catch (Exception ex) when (ex is GraphException or HttpRequestException or TaskCanceledException)
        {
            Log.Error("Jira result check failed", ex);
        }
        finally
        {
            _jiraChecking = false;
        }
    }

    private void ApplyJira(Guid requestId, string json)
    {
        if (_jiraRequest?.Id != requestId) return;
        _jiraRequest = null;

        if (Jira.Parse(json, out var error) is not { } result || result.RequestId != requestId)
        {
            JiraNote($"answer {requestId} rejected ({error ?? "requestId inside doesn't match the file name"})");
        }
        else
        {
            SaveJiraSnapshot(result.Tickets);
            JiraNote($"got {result.Tickets.Count} ticket(s)" + (result.Skipped > 0 ? $", skipped {result.Skipped} incomplete" : ""));
        }
        Changed?.Invoke();
    }

    private void JiraNote(string line)
    {
        _jiraLast = $"{DateTime.Now:HH:mm:ss}  {line}";
        Log.Info("Jira: " + line);
    }

    /// <summary>
    /// Plans a ticket: the open item already made from it, or a new one. Nothing is written to
    /// Jira, and Done on the item is only rNotice's Done. Cancelling saves nothing.
    /// </summary>
    public void PlanJira(string key, Window? owner)
    {
        if (Jira.OpenItemFor(_store.List(Stage.Intake, Stage.Planned), key) is { } open)
        {
            Plan(open.Id, owner);
            return;
        }
        if (JiraTickets?.Tickets.FirstOrDefault(t => t.Key == key) is not { } ticket) return;

        var now = DateTimeOffset.UtcNow;
        var draft = Jira.From(ticket, _settings.JiraUrl, now);
        if (ShowPlanDialog(draft, except: Guid.Empty, owner) is not { } dialog) return;
        draft = Retitled(draft, dialog);

        _store.Save(draft.Plan(dialog.StartUtc, dialog.StartUtc is null ? null : dialog.Minutes,
            dialog.Promote, dialog.Promote ? _settings.PlanAlertLeadMinutes : 0), now);
        Log.Info(dialog.StartUtc is { } start
            ? $"Jira {key} planned for {Display.Time(start)}, {dialog.Minutes} min"
            : $"Jira {key} added with no time");
        Changed?.Invoke();
        _ = PromoteAsync();
    }

    /// <summary>An open rNotice item made from this ticket, for the tab to mark.</summary>
    public Item? JiraItem(string key) => Jira.OpenItemFor(_store.List(Stage.Intake, Stage.Planned), key);
}
