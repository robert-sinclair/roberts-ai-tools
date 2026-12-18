using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using rNotice.Core.Items;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace rNotice.Agent;

internal enum TrayState
{
    /// <summary>Polling fine, nothing urgent waiting.</summary>
    Normal,

    /// <summary>P1 or P2 waiting in Intake.</summary>
    Attention,

    /// <summary>Sign-in needed or a source failing. The queue may be stale.</summary>
    Warning
}

/// <summary>
/// The notification-area icon and its menu. Icons are drawn at runtime, as in rMic, so they
/// stay in sync and scale cleanly.
/// </summary>
internal sealed class Tray : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly AgentHost _host;
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _statusItem;
    private readonly WinForms.ToolStripMenuItem _signInItem;
    private readonly WinForms.ToolStripMenuItem _startupItem;
    private readonly WinForms.ToolStripMenuItem _captureItem;
    private readonly WinForms.ToolStripMenuItem _reportItem;
    private readonly WinForms.ToolStripMenuItem _draftsItem;
    private readonly Dictionary<TrayState, Drawing.Icon> _icons = [];
    private readonly List<IntPtr> _handles = [];

    public Tray(AgentHost host)
    {
        _host = host;
        foreach (var state in Enum.GetValues<TrayState>()) _icons[state] = Build(state, 32);

        _statusItem = new WinForms.ToolStripMenuItem("Starting…") { Enabled = false };
        _signInItem = new WinForms.ToolStripMenuItem("Sign in…", null, (_, _) => _host.SignIn())
        {
            Visible = false,
            ToolTipText = "Sign in with your Bravura account so rNotice can read your mail, chats and calendar"
        };
        _startupItem = new WinForms.ToolStripMenuItem("Start with Windows", null, OnStartupClicked)
        {
            Checked = AutoStart.IsEnabled(),
            ToolTipText = "Starts rNotice when you sign in to Windows"
        };

        // A tick box that saves its setting straight away. The menu shows what the host holds.
        WinForms.ToolStripMenuItem Toggle(string text, string tip, Func<bool> get, Action<bool> set)
        {
            var item = new WinForms.ToolStripMenuItem(text) { Checked = get(), ToolTipText = tip };
            item.Click += (_, _) =>
            {
                set(!get());
                item.Checked = get();
            };
            return item;
        }

        var mailItem = Toggle("Read my mail",
            "Reads your recent mail into Intake. Off: it stops adding mail to Intake. Items already there stay.",
            () => _host.MailEnabled, _host.SetMailEnabled);
        var teamsItem = Toggle("Read my Teams chats",
            "Reads the Teams chats you watch into Intake. Off: it stops, and the chat routine waits too.",
            () => _host.TeamsEnabled, _host.SetTeamsEnabled);
        var presenceItem = Toggle("Read my Teams presence",
            "Reads your Teams presence in meetings. Off: alerts and prompts always show, and joins made in Teams aren't detected.",
            () => _host.PresenceEnabled, _host.SetPresenceEnabled);
        var calendarItem = Toggle("Put planned tasks on my calendar by default",
            "Starting tick for \"Put it on my Outlook calendar\" on a task with no planned time. Events are tentative, no attendees.",
            () => _host.PromoteByDefault, _host.SetPromoteByDefault);

        // Ticked by default. Untick to take a screenshot or share the alert in a call.
        _captureItem = new WinForms.ToolStripMenuItem("Hide from screen capture", null, (_, _) =>
        {
            _host.SetHideFromCapture(!_host.HideFromCapture);
            _captureItem!.Checked = _host.HideFromCapture;
        })
        {
            Checked = _host.HideFromCapture,
            ToolTipText = "Asks Windows to keep most rNotice windows out of screenshots and screen captures. Untick to show someone rNotice."
        };

        // The work report (P2.7): off by default.
        _reportItem = new WinForms.ToolStripMenuItem("Work report every 30 min", null, (_, _) =>
        {
            _host.SetWorkReport(!_host.WorkReportEnabled);
            _reportItem!.Checked = _host.WorkReportEnabled;
        })
        {
            Checked = _host.WorkReportEnabled,
            ToolTipText = "At :29 and :59 in work hours, asks what you worked on and adds it to work-report.xlsx in OneDrive"
        };

        // The unsent email check (0.16.0): on by default. Same switch as Dev view → Check Outlook drafts.
        _draftsItem = new WinForms.ToolStripMenuItem("Alert on email drafts", null, (_, _) =>
        {
            _host.SetDraftCheck(!_host.DraftCheckEnabled);
            _draftsItem!.Checked = _host.DraftCheckEnabled;
        })
        {
            Checked = _host.DraftCheckEnabled,
            ToolTipText = "Lists drafts you forgot to send with the work report, reviews every draft at 09:00 and checks again at 15:45"
        };

        var menu = new WinForms.ContextMenuStrip();
        // The Dev view can switch these too: show what's true each time the menu opens.
        menu.Opening += (_, _) =>
        {
            _draftsItem.Checked = _host.DraftCheckEnabled;
            _reportItem.Checked = _host.WorkReportEnabled;
        };
        menu.Items.AddRange(
        [
            _statusItem,
            _signInItem,
            new WinForms.ToolStripSeparator(),
            new WinForms.ToolStripMenuItem($"Open queue ({HotKeyWindow.Description})", null, (_, _) => _host.OpenQueue())
                {
                    Font = new Drawing.Font(WinForms.Control.DefaultFont, Drawing.FontStyle.Bold),
                    ToolTipText = "Opens the queue: Intake, Done, Completed tickets, Create and Jira tabs, and your planned day"
                },
            new WinForms.ToolStripMenuItem("Refresh now", null, (_, _) => _host.RefreshNow())
                { ToolTipText = "Checks your calendar and workbook now, plus mail and Teams if they are switched on." },
            new WinForms.ToolStripMenuItem("Preview meeting alert", null, (_, _) => _host.PreviewMeetingAlert())
                { ToolTipText = "Shows your next meeting's alert as it will look before it starts. Its buttons act on that real meeting." },
            new WinForms.ToolStripMenuItem("Ticket queue…", null, (_, _) => _host.OpenTicketQueue(null, null))
                { ToolTipText = "Opens your ordered list of case numbers, each marked Not started, Started or Complete" },
            new WinForms.ToolStripMenuItem("Dev view", null, (_, _) => _host.OpenDevView())
                { ToolTipText = "Technical status: timers, presence, and the routine and Jira set-up" },
            _reportItem,
            _draftsItem,
            new WinForms.ToolStripSeparator(),
            new WinForms.ToolStripMenuItem("Ignored senders…", null, (_, _) => _host.OpenIgnoredSenders())
                { ToolTipText = "Senders or domains whose mail rNotice ignores. Add or remove them here." },
            new WinForms.ToolStripMenuItem("Watched Teams chats…", null, (_, _) => _host.OpenWatchedChats())
                { ToolTipText = "Choose which Teams chats rNotice watches" },
            new WinForms.ToolStripSeparator(),
            mailItem,
            teamsItem,
            presenceItem,
            calendarItem,
            new WinForms.ToolStripSeparator(),
            _captureItem,
            _startupItem,
            new WinForms.ToolStripMenuItem("Open log folder", null, (_, _) => OpenFolder(Paths.Logs))
                { ToolTipText = "Opens the folder with rNotice's log files" },
            new WinForms.ToolStripMenuItem("Open settings file", null, (_, _) => OpenFolder(Paths.Root))
                { ToolTipText = "Opens the data folder with settings.json. Edit it only while rNotice is closed." },
            new WinForms.ToolStripSeparator(),
            new WinForms.ToolStripMenuItem("Exit rNotice", null, (_, _) => _host.Exit())
                { ToolTipText = "Closes rNotice. It starts again at your next sign-in if Start with Windows is ticked." }
        ]);

        _icon = new WinForms.NotifyIcon
        {
            Icon = _icons[TrayState.Normal],
            Text = "rNotice",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.DoubleClick += (_, _) => _host.OpenQueue();
        _icon.BalloonTipClicked += (_, _) => _host.OpenQueue();
    }

    /// <summary>A toast. On Windows 10 and 11 a balloon is shown as a notification.</summary>
    public void Notify(string title, string text) =>
        _icon.ShowBalloonTip(5000, Truncate(title, 60), Truncate(text, 200), WinForms.ToolTipIcon.Info);

    public void Refresh()
    {
        var now = DateTimeOffset.UtcNow;
        var open = _host.Items().Where(i => i.Stage == Stage.Intake).ToList();
        var urgent = open.Count(i => QueueOrder.NeedsAttention(i, now));
        var failing = _host.Statuses.Where(s => s.Failing).ToList();

        var state = _host.NeedsSignIn || failing.Count > 0 ? TrayState.Warning
            : urgent > 0 ? TrayState.Attention
            : TrayState.Normal;

        _icon.Icon = _icons[state];
        _signInItem.Visible = _host.NeedsSignIn;

        var status = _host.NeedsSignIn ? "Sign-in needed — click Sign in"
            : failing.Count > 0 ? $"{failing[0].Name}: {failing[0].Summary}"
            : $"{open.Count} in intake, {urgent} urgent";
        _statusItem.Text = status;
        _icon.Text = Truncate($"rNotice — {status}", 127);
    }

    private void OnStartupClicked(object? sender, EventArgs e)
    {
        var want = !_startupItem.Checked;
        if (AutoStart.Set(want)) _startupItem.Checked = want;
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    /// <summary>A rounded square with a bell-like dot, coloured by state.</summary>
    private Drawing.Icon Build(TrayState state, int size)
    {
        var color = state switch
        {
            TrayState.Attention => Drawing.Color.FromArgb(0xE0, 0x8B, 0x1E),
            TrayState.Warning => Drawing.Color.FromArgb(0x8A, 0x8A, 0x8A),
            _ => Drawing.Color.FromArgb(0x2B, 0x6C, 0xB0)
        };

        using var bitmap = new Drawing.Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Drawing.Color.Transparent);

            var r = size / 5f;
            using var path = new GraphicsPath();
            var rect = new Drawing.RectangleF(1, 1, size - 2, size - 2);
            path.AddArc(rect.X, rect.Y, r, r, 180, 90);
            path.AddArc(rect.Right - r, rect.Y, r, r, 270, 90);
            path.AddArc(rect.Right - r, rect.Bottom - r, r, r, 0, 90);
            path.AddArc(rect.X, rect.Bottom - r, r, r, 90, 90);
            path.CloseFigure();
            using (var fill = new Drawing.SolidBrush(color)) g.FillPath(fill, path);

            var glyph = state == TrayState.Warning ? "!" : "N";
            using var font = new Drawing.Font("Segoe UI", size * 0.55f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var white = new Drawing.SolidBrush(Drawing.Color.White);
            var format = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
            g.DrawString(glyph, font, white, new Drawing.RectangleF(0, 1, size, size), format);
        }

        var handle = bitmap.GetHicon();
        _handles.Add(handle);
        return Drawing.Icon.FromHandle(handle);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var icon in _icons.Values) icon.Dispose();
        foreach (var h in _handles) DestroyIcon(h);
    }
}
