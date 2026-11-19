using rNotice.Core.Items;

namespace rNotice.Agent;

/// <summary>
/// The full text of a mail item, read when you select it in the queue (0.13.2). Graph's preview,
/// which is all the store keeps, stops at 255 characters. This reads the one message's body
/// (<c>Mail.Read</c>, already granted) and keeps it in memory for the detail pane only: never
/// written to the store, never logged, never sent anywhere. So "rNotice never stores a full
/// body", as IT was told, still holds.
/// </summary>
internal sealed partial class AgentHost
{
    /// <summary>40 × Graph's 255-character preview (Robert, 2026-11-19).</summary>
    public const int MailFullLength = 40 * 255;

    /// <summary>A handful of recent messages, so going back and forth doesn't read them again.</summary>
    private const int MailFullKept = 30;

    private readonly Dictionary<Guid, string> _fullMail = [];
    private readonly Queue<Guid> _fullMailOrder = new();

    /// <summary>The full text already read for this item this session, or null.</summary>
    public string? FullMail(Guid id) => _fullMail.GetValueOrDefault(id);

    /// <summary>A mail item whose full text can be read: one with its message id.</summary>
    public static bool HasFullMail(Item item) => item.Source == Source.Mail && !string.IsNullOrEmpty(item.SourceId);

    /// <summary>Reads the message's text, up to <see cref="MailFullLength"/> characters, and keeps it in memory.</summary>
    public async Task<string> LoadFullMailAsync(Item item)
    {
        if (_fullMail.TryGetValue(item.Id, out var known)) return known;
        var text = await _mail.GetTextBodyAsync(item.SourceId, CancellationToken.None);
        // Cut with an ellipsis, so a cut text is one longer than the limit: the pane says so.
        if (text.Length > MailFullLength) text = text[..MailFullLength].TrimEnd() + "…";
        _fullMail[item.Id] = text;
        _fullMailOrder.Enqueue(item.Id);
        while (_fullMailOrder.Count > MailFullKept) _fullMail.Remove(_fullMailOrder.Dequeue());
        return text;
    }
}
