using System.Net.Http.Headers;
using rNotice.Core.Scheduling;

namespace rNotice.Core.Graph;

/// <summary>
/// The work report spreadsheet (P2.7) in OneDrive, next to the actions workbook: create it if
/// missing, and add rows to its <c>Reports</c> table. Rows are only ever added, never edited or
/// deleted. Sessionless, like the actions workbook. <c>Files.ReadWrite</c>, already granted.
/// </summary>
public sealed class ReportWorkbookClient(GraphClient graph, string folder, string fileName = "work-report.xlsx")
{
    public const string TableName = "Reports";

    private readonly GraphClient _graph = graph;
    private string Path => $"/me/drive/root:/{Uri.EscapeDataString(folder)}/{Uri.EscapeDataString(fileName)}";

    public string DisplayPath => $"/{folder}/{fileName}";

    /// <summary>The file's drive item id, or null if it doesn't exist.</summary>
    public async Task<string?> GetFileIdAsync(CancellationToken ct)
    {
        try
        {
            var item = await _graph.GetAsync($"{Path}?$select=id", ct).ConfigureAwait(false);
            return item.GetProperty("id").GetString();
        }
        catch (GraphException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// A blank workbook with the header row as a table named <c>Reports</c>. Every column but
    /// Minutes is text, so Excel doesn't turn dates and times into numbers. <c>conflictBehavior=fail</c>:
    /// a file that appeared meanwhile is never overwritten.
    /// </summary>
    public async Task<string> CreateAsync(CancellationToken ct)
    {
        var bytes = WorkbookClient.BlankWorkbook();
        var uploaded = await _graph.SendAsync(HttpMethod.Put, $"{Path}:/content?@microsoft.graph.conflictBehavior=fail",
            () => new ByteArrayContent(bytes)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet") }
            }, ct).ConfigureAwait(false);

        var id = uploaded.GetProperty("id").GetString()!;
        var wb = $"/me/drive/items/{id}/workbook";
        var headers = WorkReport.Headers;
        var last = (char)('A' + headers.Length - 1);

        await _graph.SendJsonAsync(HttpMethod.Patch, $"{wb}/worksheets('Sheet1')/range(address='A1:{last}1')",
            new { values = new[] { headers } }, ct).ConfigureAwait(false);

        var minutes = Array.IndexOf(headers, "Minutes");
        var formats = Enumerable.Range(0, 4000)
            .Select(_ => headers.Select((_, i) => i == minutes ? "0" : "@").ToArray()).ToArray();
        await _graph.SendJsonAsync(HttpMethod.Patch, $"{wb}/worksheets('Sheet1')/range(address='A2:{last}4001')",
            new { numberFormat = formats }, ct).ConfigureAwait(false);

        var table = await _graph.SendJsonAsync(HttpMethod.Post, $"{wb}/tables/add",
            new { address = $"Sheet1!A1:{last}1", hasHeaders = true }, ct).ConfigureAwait(false);
        await _graph.SendJsonAsync(HttpMethod.Patch, $"{wb}/tables/{Uri.EscapeDataString(table.GetProperty("id").GetString()!)}",
            new { name = TableName }, ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Adds the rows to the end of the table, in one call.</summary>
    public Task AddRowsAsync(string fileId, IReadOnlyList<object[]> rows, CancellationToken ct) =>
        _graph.SendJsonAsync(HttpMethod.Post, $"/me/drive/items/{fileId}/workbook/tables/{TableName}/rows/add",
            new { index = (int?)null, values = rows }, ct);
}
