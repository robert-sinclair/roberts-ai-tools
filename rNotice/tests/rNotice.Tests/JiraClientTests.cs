using System.Net;
using System.Text;
using rNotice.Core.Routines;

namespace rNotice.Tests;

/// <summary>Reading Jira directly with an API token (0.13.0).</summary>
public class JiraClientTests
{
    private const string Site = "https://bravura-security.atlassian.net";
    private const string Jql = "project = SAASK AND statusCategory != Done";
    private const string CloudId = "11111111-2222-3333-4444-555555555555";

    private static string Issue(string key, string created = "2026-11-02T09:15:00.000-0600", string? assignee = "Jane Doe") =>
        "{\"key\":\"" + key + "\",\"fields\":{\"summary\":\"Summary of " + key + "\",\"status\":{\"name\":\"To Do\"}," +
        "\"priority\":{\"name\":\"High\"},\"assignee\":" + (assignee is null ? "null" : "{\"displayName\":\"" + assignee + "\"}") +
        ",\"created\":\"" + created + "\",\"issuetype\":{\"name\":\"Task\"}}}";

    private static string Page(bool last, string? next, params string[] issues) =>
        $$"""{"issues":[{{string.Join(",", issues)}}],"isLast":{{(last ? "true" : "false")}}{{(next is null ? "" : $",\"nextPageToken\":\"{next}\"")}}}""";

    [Fact]
    public async Task Searches_the_site_with_basic_auth_and_reads_the_tickets()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1"), Issue("SAASK-2", assignee: null)));

        var (tickets, skipped) = await new JiraClient(new HttpClient(fake)).SearchAsync(Site, "me@example.com", "tok", Jql, default);

        var req = fake.Requests.Single();
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal($"{Site}/rest/api/3/search/jql", req.RequestUri!.ToString());
        Assert.Equal("Basic", req.Headers.Authorization!.Scheme);
        Assert.Equal("me@example.com:tok", Encoding.UTF8.GetString(Convert.FromBase64String(req.Headers.Authorization.Parameter!)));
        Assert.Contains("\"jql\":\"project = SAASK AND statusCategory != Done\"", fake.Bodies.Single());

        Assert.Equal(0, skipped);
        Assert.Equal(["SAASK-1", "SAASK-2"], tickets.Select(t => t.Key));
        var first = tickets[0];
        Assert.Equal(("To Do", "High", "Jane Doe", "Task"), (first.Status, first.Priority, first.Owner, first.Type));
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 15, 15, 0, TimeSpan.Zero), first.CreatedUtc);
        Assert.Null(tickets[1].Owner);
    }

    [Fact]
    public async Task Follows_the_next_page_token()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.OK, Page(false, "p2", Issue("SAASK-1")))
            .Respond(HttpStatusCode.OK, Page(true, null, Issue("SAASK-2")));

        var (tickets, _) = await new JiraClient(new HttpClient(fake)).SearchAsync(Site, "me@example.com", "tok", Jql, default);

        Assert.Equal(2, tickets.Count);
        Assert.Contains("\"nextPageToken\":\"p2\"", fake.Bodies[1]);
    }

    [Fact]
    public async Task Skips_an_issue_without_a_valid_key_or_created_date()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK,
            Page(true, null, Issue("SAASK-1"), Issue("not a key"), Issue("SAASK-3", created: "yesterday")));

        var (tickets, skipped) = await new JiraClient(new HttpClient(fake)).SearchAsync(Site, "me@example.com", "tok", Jql, default);

        Assert.Equal("SAASK-1", tickets.Single().Key);
        Assert.Equal(2, skipped);
    }

    [Fact]
    public async Task A_token_the_site_refuses_is_tried_through_the_gateway_which_is_then_remembered()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.Unauthorized, "{}")
            .Respond(HttpStatusCode.OK, $$"""{"cloudId":"{{CloudId}}"}""")
            .Respond(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1")))
            .Respond(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1")));
        var client = new JiraClient(new HttpClient(fake));

        await client.SearchAsync(Site, "me@example.com", "scoped", Jql, default);
        await client.SearchAsync(Site, "me@example.com", "scoped", Jql, default);

        Assert.Equal(
        [
            $"{Site}/rest/api/3/search/jql",
            $"{Site}/_edge/tenant_info",
            $"https://api.atlassian.com/ex/jira/{CloudId}/rest/api/3/search/jql",
            $"https://api.atlassian.com/ex/jira/{CloudId}/rest/api/3/search/jql",
        ], fake.Requests.Select(r => r.RequestUri!.ToString()));
        Assert.Null(fake.Requests[1].Headers.Authorization);   // the token never goes to tenant_info
    }

    [Fact]
    public async Task A_scoped_token_whose_site_search_comes_back_empty_is_tried_through_the_gateway()
    {
        // The site answers the search 200 with no issues (as if anonymous) but refuses the token on /myself.
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.OK, Page(true, null))
            .Respond(HttpStatusCode.Unauthorized, "{}")
            .Respond(HttpStatusCode.OK, $$"""{"cloudId":"{{CloudId}}"}""")
            .Respond(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1")))
            .Respond(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1")));
        var client = new JiraClient(new HttpClient(fake));

        var (tickets, _) = await client.SearchAsync(Site, "me@example.com", "scoped", Jql, default);
        await client.SearchAsync(Site, "me@example.com", "scoped", Jql, default);

        Assert.Equal("SAASK-1", tickets.Single().Key);
        Assert.Equal(
        [
            $"{Site}/rest/api/3/search/jql",
            $"{Site}/rest/api/3/myself",
            $"{Site}/_edge/tenant_info",
            $"https://api.atlassian.com/ex/jira/{CloudId}/rest/api/3/search/jql",
            $"https://api.atlassian.com/ex/jira/{CloudId}/rest/api/3/search/jql",   // remembered: no second /myself
        ], fake.Requests.Select(r => r.RequestUri!.ToString()));
        Assert.Equal("me@example.com:scoped",
            Encoding.UTF8.GetString(Convert.FromBase64String(fake.Requests[1].Headers.Authorization!.Parameter!)));
    }

    [Fact]
    public async Task A_filter_that_finds_nothing_with_a_token_the_site_accepts_stays_on_the_site()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.OK, Page(true, null))
            .Respond(HttpStatusCode.OK, """{"accountId":"abc"}""")
            .Respond(HttpStatusCode.OK, Page(true, null));
        var client = new JiraClient(new HttpClient(fake));

        var (first, _) = await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);
        var (second, _) = await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(
        [
            $"{Site}/rest/api/3/search/jql",
            $"{Site}/rest/api/3/myself",
            $"{Site}/rest/api/3/search/jql",   // remembered: no second /myself
        ], fake.Requests.Select(r => r.RequestUri!.ToString()));
    }

    /// <summary>Answers each request from a function, which may throw; records the addresses asked.</summary>
    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Uris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uris.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task A_failed_check_of_the_site_leaves_an_empty_result_empty_and_is_made_again_next_time()
    {
        var handler = new Scripted(r => r.RequestUri!.AbsolutePath.EndsWith("/myself")
            ? throw new HttpRequestException("network down")
            : Json(HttpStatusCode.OK, Page(true, null)));
        var client = new JiraClient(new HttpClient(handler));

        var (first, _) = await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);
        var (second, _) = await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);

        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Equal(
        [
            $"{Site}/rest/api/3/search/jql",
            $"{Site}/rest/api/3/myself",
            $"{Site}/rest/api/3/search/jql",   // not remembered: the check is made again
            $"{Site}/rest/api/3/myself",
        ], handler.Uris);
    }

    [Fact]
    public async Task A_timeout_on_the_check_leaves_an_empty_result_empty_and_is_made_again_next_time()
    {
        var handler = new Scripted(r => r.RequestUri!.AbsolutePath.EndsWith("/myself")
            ? throw new TaskCanceledException("timed out")   // not the caller's token
            : Json(HttpStatusCode.OK, Page(true, null)));

        var client = new JiraClient(new HttpClient(handler));
        var (tickets, _) = await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);
        await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);

        Assert.Empty(tickets);
        Assert.Equal(2, handler.Uris.Count(u => u.EndsWith("/myself")));   // nothing remembered
    }

    [Fact]
    public async Task Cancelling_during_the_check_still_cancels()
    {
        using var cts = new CancellationTokenSource();
        var handler = new Scripted(r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("/myself")) return Json(HttpStatusCode.OK, Page(true, null));
            cts.Cancel();
            throw new TaskCanceledException("cancelled", null, cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new JiraClient(new HttpClient(handler)).SearchAsync(Site, "me@example.com", "classic", Jql, cts.Token));
    }

    [Fact]
    public async Task A_403_on_the_check_sends_an_empty_search_to_the_gateway()
    {
        var handler = new Scripted(r => r.RequestUri!.AbsolutePath switch
        {
            "/rest/api/3/myself" => Json(HttpStatusCode.Forbidden, "{}"),
            "/_edge/tenant_info" => Json(HttpStatusCode.OK, $$"""{"cloudId":"{{CloudId}}"}"""),
            _ when r.RequestUri!.Host == "api.atlassian.com" => Json(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1"))),
            _ => Json(HttpStatusCode.OK, Page(true, null)),
        });

        var (tickets, _) = await new JiraClient(new HttpClient(handler)).SearchAsync(Site, "me@example.com", "scoped", Jql, default);

        Assert.Equal("SAASK-1", tickets.Single().Key);
        Assert.Equal($"https://api.atlassian.com/ex/jira/{CloudId}/rest/api/3/search/jql", handler.Uris[^1]);
    }

    [Fact]
    public async Task A_server_error_on_the_check_leaves_an_empty_result_and_is_made_again_next_time()
    {
        var handler = new Scripted(r => r.RequestUri!.AbsolutePath.EndsWith("/myself")
            ? Json(HttpStatusCode.InternalServerError, "{}")
            : Json(HttpStatusCode.OK, Page(true, null)));

        var client = new JiraClient(new HttpClient(handler));
        var (tickets, _) = await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);
        await client.SearchAsync(Site, "me@example.com", "classic", Jql, default);

        Assert.Empty(tickets);
        Assert.Equal(
        [
            $"{Site}/rest/api/3/search/jql", $"{Site}/rest/api/3/myself",
            $"{Site}/rest/api/3/search/jql", $"{Site}/rest/api/3/myself",
        ], handler.Uris);
    }

    [Fact]
    public async Task A_refused_check_and_a_refused_gateway_says_so()
    {
        var handler = new Scripted(r => r.RequestUri!.AbsolutePath switch
        {
            "/rest/api/3/myself" => Json(HttpStatusCode.Unauthorized, "{}"),
            "/_edge/tenant_info" => Json(HttpStatusCode.OK, $$"""{"cloudId":"{{CloudId}}"}"""),
            _ when r.RequestUri!.Host == "api.atlassian.com" => Json(HttpStatusCode.Unauthorized, "{}"),
            _ => Json(HttpStatusCode.OK, Page(true, null)),
        });

        var ex = await Assert.ThrowsAsync<JiraException>(() =>
            new JiraClient(new HttpClient(handler)).SearchAsync(Site, "me@example.com", "bad", Jql, default));
        Assert.Contains("refused", ex.Message);
    }

    [Fact]
    public async Task Tickets_found_at_the_site_are_not_followed_by_a_check()
    {
        var handler = new Scripted(r => Json(HttpStatusCode.OK, Page(true, null, Issue("SAASK-1"))));

        var (tickets, _) = await new JiraClient(new HttpClient(handler)).SearchAsync(Site, "me@example.com", "classic", Jql, default);

        Assert.Equal("SAASK-1", tickets.Single().Key);
        Assert.Equal([$"{Site}/rest/api/3/search/jql"], handler.Uris);
    }

    [Fact]
    public async Task A_page_where_every_issue_is_skipped_is_not_followed_by_a_check()
    {
        var handler = new Scripted(r => Json(HttpStatusCode.OK, Page(true, null, Issue("not a key"))));

        var (tickets, skipped) = await new JiraClient(new HttpClient(handler)).SearchAsync(Site, "me@example.com", "classic", Jql, default);

        Assert.Empty(tickets);
        Assert.Equal(1, skipped);
        Assert.Equal([$"{Site}/rest/api/3/search/jql"], handler.Uris);
    }

    [Fact]
    public async Task Refused_both_ways_says_so()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.Unauthorized, "{}")
            .Respond(HttpStatusCode.OK, $$"""{"cloudId":"{{CloudId}}"}""")
            .Respond(HttpStatusCode.Unauthorized, "{}");

        var ex = await Assert.ThrowsAsync<JiraException>(() =>
            new JiraClient(new HttpClient(fake)).SearchAsync(Site, "me@example.com", "bad", Jql, default));
        Assert.Contains("refused", ex.Message);
    }

    [Fact]
    public async Task A_bad_filter_shows_Jiras_own_message()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.BadRequest,
            """{"errorMessages":["The value 'NOPE' does not exist for the field 'project'."],"errors":{}}""");

        var ex = await Assert.ThrowsAsync<JiraException>(() =>
            new JiraClient(new HttpClient(fake)).SearchAsync(Site, "me@example.com", "tok", "project = NOPE", default));
        Assert.Contains("'NOPE' does not exist", ex.Message);
    }

    [Theory]
    [InlineData("https://bravura-security.atlassian.net", true)]
    [InlineData("https://bravura-security.atlassian.net/", true)]
    [InlineData("http://bravura-security.atlassian.net", false)]
    [InlineData("https://atlassian.net.example.com", false)]
    [InlineData("https://bravura-security.atlassian.net/jira", false)]
    [InlineData("", false)]
    public void Only_an_Atlassian_Cloud_site_gets_the_token(string site, bool ok) => Assert.Equal(ok, JiraClient.IsSite(site));

    [Fact]
    public async Task Nothing_is_sent_to_a_site_that_isnt_Atlassian()
    {
        var fake = new FakeHandler();
        await Assert.ThrowsAsync<JiraException>(() =>
            new JiraClient(new HttpClient(fake)).SearchAsync("https://evil.example.com", "me@example.com", "tok", Jql, default));
        Assert.Empty(fake.Requests);
    }
}

public class JiraDescriptionTests
{
    private static System.Text.Json.JsonElement Json(string s) => System.Text.Json.JsonDocument.Parse(s).RootElement;

    [Fact]
    public void A_document_description_becomes_plain_text()
    {
        var adf = Json("""
            {"type":"doc","version":1,"content":[
              {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Problem"}]},
              {"type":"paragraph","content":[{"type":"text","text":"Login fails for "},{"type":"mention","attrs":{"text":"@Jane Doe"}},
                 {"type":"hardBreak"},{"type":"text","text":"since Monday."}]},
              {"type":"bulletList","content":[
                 {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"one"}]}]},
                 {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"two"}]}]}]},
              {"type":"paragraph","content":[{"type":"inlineCard","attrs":{"url":"https://example.com/x"}}]}
            ]}
            """);

        Assert.Equal("Problem\nLogin fails for @Jane Doe\nsince Monday.\n• one\n• two\nhttps://example.com/x",
            rNotice.Core.Routines.JiraClient.PlainText(adf));
    }

    [Fact]
    public void No_description_is_null() =>
        Assert.Null(rNotice.Core.Routines.JiraClient.PlainText(Json("null")));

    [Fact]
    public void A_long_description_is_cut_and_shown_when_planning()
    {
        var ticket = rNotice.Core.Routines.Jira.Ticket("SAASK-1", "Sum", "2026-11-02T09:15:00Z", "To Do", null, "Jane", "Task",
            new string('x', 5000))!;

        Assert.Equal(rNotice.Core.Routines.Jira.MaxDescription + 1, ticket.Description!.Length);   // and the ellipsis
        var item = rNotice.Core.Routines.Jira.From(ticket, "https://bravura-security.atlassian.net", DateTimeOffset.UtcNow);
        Assert.Contains("xxxx", item.Snippet);
        Assert.StartsWith("Task · To Do · Owner: Jane", item.Snippet);
    }
}
