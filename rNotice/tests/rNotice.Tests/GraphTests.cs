using System.Net;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using rNotice.Core.Graph;
using rNotice.Core.Sources;

namespace rNotice.Tests;

/// <summary>Answers requests from a queue of canned responses and records what was asked.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();
    public List<HttpRequestMessage> Requests { get; } = [];

    /// <summary>Each request's body, read when it arrived — the client disposes requests after sending.</summary>
    public List<string?> Bodies { get; } = [];

    public FakeHandler Respond(HttpStatusCode status, string json, Action<HttpResponseMessage>? tweak = null)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        tweak?.Invoke(r);
        _responses.Enqueue(r);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content?.ReadAsStringAsync(ct).GetAwaiter().GetResult());
        return Task.FromResult(_responses.Dequeue());
    }

    public GraphClient Client() => new(new HttpClient(this), _ => Task.FromResult("token"));
}

public class GraphClientTests
{
    [Fact]
    public async Task Sends_bearer_token_and_UTC_preference()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK, "{}");
        await fake.Client().GetAsync("/me", default);

        var req = fake.Requests.Single();
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Contains("outlook.timezone=\"UTC\"", req.Headers.GetValues("Prefer").Single());
        Assert.Equal("https://graph.microsoft.com/v1.0/me", req.RequestUri!.ToString());
    }

    [Fact]
    public async Task Retries_429_honouring_Retry_After()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.TooManyRequests, "{}", r => r.Headers.RetryAfter = new(TimeSpan.Zero))
            .Respond(HttpStatusCode.OK, """{"ok":true}""");

        var result = await fake.Client().GetAsync("/me", default);

        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task Does_not_retry_a_403_and_surfaces_Graph_error_code()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.Forbidden,
            """{"error":{"code":"ErrorAccessDenied","message":"Access is denied."}}""");

        var ex = await Assert.ThrowsAsync<GraphException>(() => fake.Client().GetAsync("/me", default));

        Assert.Equal((403, "ErrorAccessDenied"), (ex.Status, ex.Code));
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task Follows_nextLink_to_the_end()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.OK, """{"value":[1,2],"@odata.nextLink":"https://graph.microsoft.com/v1.0/next"}""")
            .Respond(HttpStatusCode.OK, """{"value":[3]}""");

        var all = new List<int>();
        await foreach (var v in fake.Client().GetPagedAsync("/first", default)) all.Add(v.GetInt32());

        Assert.Equal([1, 2, 3], all);
        Assert.Equal("https://graph.microsoft.com/v1.0/next", fake.Requests[1].RequestUri!.ToString());
    }

    [Fact]
    public async Task Me_falls_back_to_UPN_when_mail_is_null()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK,
            """{"id":"u1","mail":null,"userPrincipalName":"r@x.com"}""");

        var me = await fake.Client().GetMeAsync(default);

        Assert.Equal(("u1", "r@x.com"), (me.UserId, me.Address));
    }
}

public class CalendarClientTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void Maps_an_event()
    {
        var e = CalendarClient.Map(Json("""
            {
              "id": "AAMk1",
              "subject": "Cutover",
              "start": { "dateTime": "2026-10-21T16:00:00.0000000", "timeZone": "UTC" },
              "end":   { "dateTime": "2026-10-21T16:30:00.0000000", "timeZone": "UTC" },
              "isAllDay": false, "isCancelled": false, "showAs": "busy",
              "categories": ["rNotice"],
              "organizer": { "emailAddress": { "name": "Alice", "address": "a@x.com" } },
              "onlineMeeting": { "joinUrl": "https://teams.microsoft.com/l/meetup-join/abc" },
              "webLink": "https://outlook.office365.com/owa/?itemid=AAMk1"
            }
            """));

        Assert.Equal(new DateTimeOffset(2026, 10, 21, 16, 0, 0, TimeSpan.Zero), e.StartUtc);
        Assert.Equal(ShowAs.Busy, e.ShowAs);
        Assert.Equal(["rNotice"], e.Categories);
        Assert.Equal("Alice", e.Organizer);
        Assert.Equal("https://teams.microsoft.com/l/meetup-join/abc", e.JoinUrl);
    }

    [Fact]
    public void Maps_attendees_and_knows_who_else_is_in_it()
    {
        var mine = CalendarClient.Map(Json("""
            { "id": "1", "subject": "Block",
              "start": { "dateTime": "2026-10-21T16:00:00", "timeZone": "UTC" },
              "end":   { "dateTime": "2026-10-21T16:30:00", "timeZone": "UTC" },
              "isOrganizer": true, "attendees": [] }
            """));
        var shared = CalendarClient.Map(Json("""
            { "id": "2", "subject": "Sync",
              "start": { "dateTime": "2026-10-21T16:00:00", "timeZone": "UTC" },
              "end":   { "dateTime": "2026-10-21T16:30:00", "timeZone": "UTC" },
              "isOrganizer": true,
              "attendees": [ { "type": "required", "emailAddress": { "name": "Alice", "address": "a@x.com" } } ] }
            """));
        var invited = mine with { IsOrganizer = false };

        Assert.False(mine.HasOthers("me@x.com"));
        Assert.True(shared.HasOthers("me@x.com"));
        Assert.Equal(("Alice", "a@x.com", "required"), (shared.Attendees![0].Name, shared.Attendees[0].Address, shared.Attendees[0].Type));
        Assert.True(invited.HasOthers("me@x.com"));
        Assert.False((shared with { Attendees = [new EventAttendee("Me", "ME@x.com", "required")] }).HasOthers("me@x.com"));
    }

    [Fact]
    public void A_tagged_series_is_a_meeting_not_an_rNotice_task()
    {
        static CalendarEvent Ev(string type) => CalendarClient.Map(Json($$"""
            { "id": "1", "subject": "Plan Cii Upgrade", "type": "{{type}}", "categories": ["rNotice"],
              "start": { "dateTime": "2026-11-09T14:00:00", "timeZone": "UTC" },
              "end":   { "dateTime": "2026-11-09T14:15:00", "timeZone": "UTC" } }
            """));

        Assert.True(Ev("singleInstance").IsRNoticeTask("rNotice"));
        Assert.False(Ev("occurrence").IsRNoticeTask("rNotice"));
        Assert.False(Ev("exception").IsRNoticeTask("rNotice"));
        Assert.False((Ev("singleInstance") with { Categories = [] }).IsRNoticeTask("rNotice"));
    }

    [Fact]
    public async Task Calendar_read_asks_for_the_body_as_text()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK, """{"value":[]}""");
        await new CalendarClient(fake.Client()).GetViewAsync(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), default);

        var req = fake.Requests.Single();
        Assert.Equal("outlook.timezone=\"UTC\", outlook.body-content-type=\"text\"", req.Headers.GetValues("Prefer").Single());
        Assert.Contains("body", req.RequestUri!.Query);
    }

    [Fact]
    public void Meeting_description_drops_the_Teams_join_block()
    {
        var e = CalendarClient.Map(Json("""
            { "id": "1", "subject": "Follow up required",
              "start": { "dateTime": "2026-10-29T14:00:00", "timeZone": "UTC" },
              "end":   { "dateTime": "2026-10-29T15:00:00", "timeZone": "UTC" },
              "body": { "contentType": "text", "content": "00038037 · Needs attention\r\n  https://x.force.com/Case/500N/view\r\n\r\n________________________________________________________________________________\r\nMicrosoft Teams meeting\r\nJoin on your computer" } }
            """));

        Assert.Equal("00038037 · Needs attention\n  https://x.force.com/Case/500N/view", e.Body);
        Assert.Null(CalendarClient.Description("\r\n__________________________________________\r\nMicrosoft Teams meeting"));
    }

    [Fact]
    public void Missing_onlineMeeting_means_no_join_link() =>
        Assert.Null(CalendarClient.Map(Json("""
            { "id": "1", "subject": "s", "showAs": "workingElsewhere",
              "start": { "dateTime": "2026-10-21T16:00:00", "timeZone": "UTC" },
              "end":   { "dateTime": "2026-10-21T16:30:00", "timeZone": "UTC" },
              "onlineMeeting": null }
            """)).JoinUrl);

    [Fact]
    public void Non_UTC_zone_is_converted_not_trusted() =>
        Assert.Equal(new DateTimeOffset(2026, 10, 21, 22, 0, 0, TimeSpan.Zero),
            CalendarClient.Time(Json("""{ "dateTime": "2026-10-21T16:00:00", "timeZone": "Mountain Standard Time" }""")));
}

public class CalendarWriteTests
{
    [Fact]
    public async Task Created_event_is_tentative_tagged_reminded_and_has_no_attendees()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.Created, """{ "id": "new-evt" }""");
        var id = await new CalendarClient(fake.Client()).CreateEventAsync("Case 00038001", "body",
            new DateTimeOffset(2026, 10, 23, 19, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 23, 19, 30, 0, TimeSpan.Zero),
            "rNotice", 0, default);

        Assert.Equal("new-evt", id);
        var sent = JsonDocument.Parse(fake.Bodies[0]!).RootElement;
        Assert.Equal("tentative", sent.GetProperty("showAs").GetString());
        Assert.Equal("rNotice", sent.GetProperty("categories")[0].GetString());
        Assert.Equal(0, sent.GetProperty("attendees").GetArrayLength());
        Assert.Equal(("2026-10-23T19:00:00", "UTC"),
            (sent.GetProperty("start").GetProperty("dateTime").GetString(), sent.GetProperty("start").GetProperty("timeZone").GetString()));
    }

    [Fact]
    public void Event_body_is_html_with_live_links() =>
        Assert.Equal(
            "00038030 &#183; Needs attention<br>&nbsp; &nbsp; <a href=\"https://x.force.com/lightning/r/Case/500N/view\">https://x.force.com/lightning/r/Case/500N/view</a><br>a &lt; b",
            CalendarClient.BodyHtml("00038030 · Needs attention\n    https://x.force.com/lightning/r/Case/500N/view\na < b"));

    [Fact]
    public async Task Delete_refuses_an_event_without_the_rNotice_tag()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK, """{ "id": "m1", "categories": ["Blue category"] }""");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CalendarClient(fake.Client()).DeleteOwnEventAsync("m1", "rNotice", default));
        Assert.Single(fake.Requests);   // the GET only; no DELETE was sent
    }

    [Fact]
    public async Task Delete_removes_a_tagged_event_and_tolerates_one_already_gone()
    {
        var fake = new FakeHandler()
            .Respond(HttpStatusCode.OK, """{ "id": "e1", "categories": ["rNotice"] }""")
            .Respond(HttpStatusCode.NoContent, "")
            .Respond(HttpStatusCode.NotFound, """{ "error": { "code": "ErrorItemNotFound", "message": "gone" } }""");
        var client = new CalendarClient(fake.Client());

        Assert.True(await client.DeleteOwnEventAsync("e1", "rNotice", default));
        Assert.Equal(HttpMethod.Delete, fake.Requests[1].Method);
        Assert.False(await client.DeleteOwnEventAsync("e2", "rNotice", default));
    }
}

public class WorkbookClientTests
{
    private static JsonElement Values(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void Maps_rows_by_header_name_not_position()
    {
        // Columns reordered and an extra one added by hand.
        var rows = WorkbookClient.MapRows(Values("""
            [
              ["DueUtc", "Notes", "Id", "Title", "LeadMinutes", "Status"],
              ["2026-10-21T16:00:00Z", "mine", "row-1", "Rotate", 30, ""]
            ]
            """), "https://x/rNotice.xlsx");

        var r = Assert.Single(rows);
        Assert.Equal("row-1", r.Id);
        Assert.Equal("2026-10-21T16:00:00Z", r.DueUtc);
        Assert.Equal(30.0, r.LeadMinutes);
        Assert.Equal("", r.Status);
        Assert.Null(r.Priority);   // no such column
        Assert.Equal("https://x/rNotice.xlsx", r.WebUrl);
    }

    [Fact]
    public void Header_only_table_has_no_rows() =>
        Assert.Empty(WorkbookClient.MapRows(Values("""[["Id","DueUtc"]]"""), null));

    [Fact]
    public void Blank_rows_are_not_rows() =>
        // A freshly created table comes back exactly like this: header plus one empty row.
        Assert.Empty(WorkbookClient.MapRows(Values("""[["Id","DueUtc"],["",""]]"""), null));

    [Fact]
    public void Missing_required_column_is_a_schema_error() =>
        Assert.Throws<WorkbookSchemaException>(() => WorkbookClient.MapRows(Values("""[["Id","Title"]]"""), null));

    [Fact]
    public void Blank_workbook_is_a_valid_xlsx_with_Sheet1()
    {
        using var ms = new MemoryStream(WorkbookClient.BlankWorkbook());
        using var doc = SpreadsheetDocument.Open(ms, false);
        Assert.Equal("Sheet1", doc.WorkbookPart!.Workbook.Sheets!.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>().Single().Name!.Value);
    }
}

public class MailFullTextTests
{
    [Fact]
    public async Task Reads_one_message_body_as_text()
    {
        var fake = new FakeHandler().Respond(HttpStatusCode.OK, """{"body":{"contentType":"text","content":"Hi Robert,\r\n\r\n\r\n\r\nThe server is down.   \r\nThanks"}}""");

        var text = await new MailClient(fake.Client()).GetTextBodyAsync("AAMk=", default);

        Assert.Equal("Hi Robert,\n\nThe server is down.\nThanks", text);
        var req = fake.Requests.Single();
        Assert.Equal("https://graph.microsoft.com/v1.0/me/messages/AAMk%3D?$select=body", req.RequestUri!.ToString());
        Assert.Contains("outlook.body-content-type=\"text\"", req.Headers.GetValues("Prefer").Single());
    }
}
