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
