using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace rNotice.Core.Routines;

public sealed class JiraException(string message) : Exception(message);

/// <summary>
/// Reads Jira directly with your own API token (0.13.0): the Jira tab's other way in, used in
/// place of the Jira routine once a token is set. Read only. The calls are the issue search and,
/// when the site's search finds no tickets and skips none, a look at the signed-in account (<c>GET /rest/api/3/myself</c>)
/// to see whether the site accepted the token. The token goes only to your Atlassian site or
/// Atlassian's API gateway.
///
/// Two kinds of token work:
/// <list type="bullet">
/// <item>a classic API token, which Jira takes at the site address
/// (<c>https://&lt;site&gt;.atlassian.net/rest/api/3/search/jql</c>);</item>
/// <item>a scoped token (read:jira-work), which Jira takes only through the gateway
/// (<c>https://api.atlassian.com/ex/jira/&lt;cloudId&gt;/…</c>). The site's cloud ID comes from its
/// public <c>/_edge/tenant_info</c>.</item>
/// </list>
/// The site address is tried first. If Jira refuses it (401 or 403), the gateway is tried, and
/// whichever worked is remembered for next time. A scoped token's search at the site address can
/// come back 200 with no issues, as if anonymous, so an empty answer is checked with the site's
/// <c>/rest/api/3/myself</c> before it is believed: if the site refuses the token there, the
/// gateway is tried too.
/// </summary>
public sealed class JiraClient(HttpClient http)
{
    private const string Gateway = "https://api.atlassian.com/ex/jira/";
    private const int PageSize = 100;

    private static readonly string[] Fields = ["summary", "status", "priority", "assignee", "created", "issuetype", "description"];

    private readonly HttpClient _http = http;

    /// <summary>The address that worked last, and for which site.</summary>
    private (string Site, string Root)? _known;

    /// <summary>Forget which address worked: a new token may be the other kind.</summary>
    public void Forget() => _known = null;

    /// <summary>An Atlassian Cloud site: https, and a host under atlassian.net. Nothing else gets the token.</summary>
    public static bool IsSite(string? site) =>
        Uri.TryCreate(site?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.EndsWith(".atlassian.net", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath is "/" or "";

    /// <summary>
    /// The tickets the filter finds, up to <see cref="Jira.MaxTickets"/>, checked as the routine's
    /// were. Also returns how many were skipped for a missing key, summary or created date.
    /// </summary>
    public async Task<(IReadOnlyList<JiraTicket> Tickets, int Skipped)> SearchAsync(
        string site, string email, string token, string jql, CancellationToken ct)
    {
        if (!IsSite(site)) throw new JiraException($"'{site}' isn't an Atlassian Cloud site (https://….atlassian.net).");
        site = site.Trim().TrimEnd('/');
        var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email.Trim()}:{token.Trim()}")));

        // What worked last time for this site; otherwise the site, then the gateway.
        if (_known is { } known && known.Site == site)
        {
            try { return await PagesAsync(known.Root, auth, jql, ct); }
            catch (Refused ex)
            {
                _known = null;
                throw new JiraException(ex.Message);
            }
        }

        try
        {
            var result = await PagesAsync(site, auth, jql, ct);
            // Nothing found: the site may not have accepted the token at all (see above).
            var check = result.Item1.Count == 0 && result.Item2 == 0 ? await CheckSiteAsync(site, auth, ct) : SiteCheck.Accepted;
            if (check == SiteCheck.Refused) throw new Refused("Jira's site address did not accept the token.");
            // Inconclusive: the empty result stands, but the site is not remembered, so the next
            // refresh checks again and a scoped token is not stuck on an empty answer.
            if (check == SiteCheck.Accepted) _known = (site, site);
            return result;
        }
        catch (Refused) { }

        var gateway = Gateway + await CloudIdAsync(site, ct);
        try
        {
            var result = await PagesAsync(gateway, auth, jql, ct);
            _known = (site, gateway);
            return result;
        }
        catch (Refused ex)
        {
            throw new JiraException(ex.Message);
        }
    }

    private async Task<(IReadOnlyList<JiraTicket>, int)> PagesAsync(string root, AuthenticationHeaderValue auth, string jql, CancellationToken ct)
    {
        var tickets = new List<JiraTicket>();
        var skipped = 0;
        string? next = null;
        do
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/rest/api/3/search/jql");
            request.Headers.Authorization = auth;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var body = new Dictionary<string, object> { ["jql"] = jql, ["fields"] = Fields, ["maxResults"] = PageSize };
            if (next is not null) body["nextPageToken"] = next;
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new Refused($"Jira refused the email and token ({(int)response.StatusCode}). Check both, and that the token hasn't expired.");
            if (!response.IsSuccessStatusCode)
                throw new JiraException($"Jira said {(int)response.StatusCode}: {Messages(text) ?? response.ReasonPhrase}");

            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            if (r.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
                foreach (var issue in issues.EnumerateArray())
                {
                    if (tickets.Count >= Jira.MaxTickets) break;
                    if (ToTicket(issue) is { } t)
                    {
                        if (tickets.All(x => x.Key != t.Key)) tickets.Add(t);
                    }
                    else skipped++;
                }

            next = r.TryGetProperty("isLast", out var last) && last.ValueKind == JsonValueKind.True ? null
                : r.TryGetProperty("nextPageToken", out var tok) && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null;
        } while (next is not null && tickets.Count < Jira.MaxTickets);

        return (tickets, skipped);
    }

    private enum SiteCheck { Accepted, Refused, Inconclusive }

    /// <summary>
    /// Whether the site address accepts this token, from a look at the signed-in account: refused
    /// on 401 or 403, accepted on a success status, and inconclusive on any other status, a network
    /// failure or a timeout. An inconclusive check neither sends a classic token to the gateway nor
    /// turns an empty result into an error. Cancelling still cancels.
    /// </summary>
    private async Task<SiteCheck> CheckSiteAsync(string root, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, root + "/rest/api/3/myself");
        request.Headers.Authorization = auth;
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await _http.SendAsync(request, ct);
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? SiteCheck.Refused
                : response.IsSuccessStatusCode ? SiteCheck.Accepted
                : SiteCheck.Inconclusive;
        }
        catch (HttpRequestException) { return SiteCheck.Inconclusive; }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return SiteCheck.Inconclusive; }   // a timeout
    }

    /// <summary>The site's cloud ID, from its public tenant info. Needed only for a scoped token.</summary>
    private async Task<string> CloudIdAsync(string site, CancellationToken ct)
    {
        using var response = await _http.GetAsync(site + "/_edge/tenant_info", ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (response.IsSuccessStatusCode && doc.RootElement.TryGetProperty("cloudId", out var id) &&
                Guid.TryParse(id.GetString(), out var cloudId))
                return cloudId.ToString("D");
        }
        catch (JsonException) { }
        throw new JiraException("Jira refused the email and token at the site, and the site's cloud ID couldn't be read to try the gateway.");
    }

    /// <summary>One issue from the search, as a ticket; null when the key, summary or created date is missing.</summary>
    internal static JiraTicket? ToTicket(JsonElement issue)
    {
        if (issue.ValueKind != JsonValueKind.Object || !issue.TryGetProperty("fields", out var f) || f.ValueKind != JsonValueKind.Object)
            return null;
        return Jira.Ticket(Str(issue, "key"), Str(f, "summary"), Created(Str(f, "created")),
            Name(f, "status", "name"), Name(f, "priority", "name"), Name(f, "assignee", "displayName"), Name(f, "issuetype", "name"),
            f.TryGetProperty("description", out var d) ? PlainText(d) : null);
    }

    /// <summary>
    /// A description as plain text. API v3 sends it as an Atlassian Document Format tree; the text
    /// is its <c>text</c> nodes, with a line break after each block and a bullet before each list
    /// item. Mentions, emoji and links keep their visible text. A plain string is taken as it is.
    /// </summary>
    internal static string? PlainText(JsonElement description)
    {
        if (description.ValueKind == JsonValueKind.String) return description.GetString();
        if (description.ValueKind != JsonValueKind.Object) return null;

        var text = new StringBuilder();
        Walk(description, text);
        var flat = Regex.Replace(text.ToString().Replace("\r", ""), @"[ \t]+\n", "\n");
        flat = Regex.Replace(flat, @"\n{3,}", "\n\n").Trim();
        return flat.Length > 0 ? flat : null;

        static void Walk(JsonElement node, StringBuilder text)
        {
            if (node.ValueKind != JsonValueKind.Object) return;
            var type = node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var attrs = node.TryGetProperty("attrs", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;

            switch (type)
            {
                case "text":
                    // Not trimmed: the spaces between runs of text are in the runs.
                    if (node.TryGetProperty("text", out var run) && run.ValueKind == JsonValueKind.String) text.Append(run.GetString());
                    return;
                case "hardBreak":
                    text.Append('\n');
                    return;
                case "mention":
                case "emoji":
                    if (attrs.ValueKind == JsonValueKind.Object) text.Append(Str(attrs, "text") ?? Str(attrs, "shortName"));
                    return;
                case "inlineCard":
                case "blockCard":
                    if (attrs.ValueKind == JsonValueKind.Object) text.Append(Str(attrs, "url"));
                    if (type == "blockCard") text.Append('\n');
                    return;
                case "rule":
                    text.Append("\n---\n");
                    return;
                case "listItem":
                    text.Append("• ");
                    break;
            }

            if (node.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                foreach (var child in content.EnumerateArray()) Walk(child, text);

            if (type is "paragraph" or "heading" or "codeBlock" or "blockquote" or "tableRow" or "mediaSingle" or "panel")
                text.Append('\n');
            else if (type is "tableCell" or "tableHeader")
                text.Append(" | ");
        }
    }

    /// <summary>Jira writes the offset without a colon (<c>-0600</c>); .NET wants one.</summary>
    private static string? Created(string? s) => s is null ? null : Regex.Replace(s, @"([+-]\d{2})(\d{2})$", "$1:$2");

    private static string? Name(JsonElement fields, string field, string name) =>
        fields.TryGetProperty(field, out var o) && o.ValueKind == JsonValueKind.Object ? Str(o, name) : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s &&
        !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>Jira's own error text: <c>errorMessages</c>, then <c>errors</c>.</summary>
    private static string? Messages(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            var all = new List<string>();
            if (r.TryGetProperty("errorMessages", out var m) && m.ValueKind == JsonValueKind.Array)
                all.AddRange(m.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
            if (r.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Object)
                all.AddRange(e.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Select(p => $"{p.Name}: {p.Value.GetString()}"));
            return all.Count > 0 ? string.Join(" ", all) : null;
        }
        catch (JsonException) { return null; }
    }

    private sealed class Refused(string message) : Exception(message);
}
