using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using rNotice.Core.Rules;
using WinForms = System.Windows.Forms;

namespace rNotice.Agent;

/// <summary>
/// One draft as a row: subject, who it's to, when it was last edited, then Open in Outlook and
/// Ignore (or Stop ignoring). Used by the work report's window and by <see cref="DraftsWindow"/>.
/// </summary>
internal static class DraftRow
{
    public static FrameworkElement Build(AgentHost host, Draft draft, bool ignored)
    {
        var edited = TimeZoneInfo.ConvertTime(draft.LastEditedUtc, host.ReportZone);
        var when = edited.Date == TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, host.ReportZone).Date
            ? edited.ToString("HH:mm") : edited.ToString("ddd d MMM HH:mm");

        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        text.Inlines.Add(new System.Windows.Documents.Run(draft.Subject) { FontWeight = FontWeights.SemiBold });
        var detail = new System.Windows.Documents.Run($"\nTo {Drafts.ToLine(draft)} · last edited {when}") { Foreground = Brushes.DimGray, FontSize = 12 };
        text.Inlines.Add(detail);

        var open = new Button { Content = "Open", Padding = new Thickness(10, 1, 10, 1), Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Opens the draft in Outlook, so you can send it", IsEnabled = draft.WebLink is not null };
        open.Click += (_, _) => AgentHost.OpenLink(draft.WebLink);

        var ignore = new Button { Padding = new Thickness(10, 1, 10, 1), Margin = new Thickness(6, 0, 0, 0) };
        void Show(bool now)
        {
            ignore.Content = now ? "Stop ignoring" : "Ignore";
            ignore.ToolTip = now
                ? "Lists it again with your unsent emails"
                : "Not listed with your unsent emails again. The 09:00 review still shows it.";
            detail.Text = $"\nTo {Drafts.ToLine(draft)} · last edited {when}" + (now ? " · ignored" : "");
        }
        Show(ignored);
        ignore.Click += (_, _) =>
        {
            ignored = !ignored;
            host.IgnoreDraft(draft.Id, ignored);
            Show(ignored);
        };

        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0), LastChildFill = true };
        DockPanel.SetDock(ignore, Dock.Right);
        DockPanel.SetDock(open, Dock.Right);
        row.Children.Add(ignore);
        row.Children.Add(open);
        row.Children.Add(text);
        return row;
    }
}

/// <summary>
/// The 09:00 review of every draft, ignored ones included, or the 15:45 check of what's still
/// unsent. Small, bottom right, doesn't take focus, like the work report.
/// </summary>
internal sealed class DraftsWindow : Window
{
    public DraftsWindow(AgentHost host, IReadOnlyList<Draft> drafts, bool review)
    {
        Title = "rNotice drafts";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        SetResourceReference(BackgroundProperty, SystemColors.WindowBrushKey);

        var ignored = host.IgnoredDrafts;
        var list = new StackPanel();
        foreach (var d in drafts) list.Children.Add(DraftRow.Build(host, d, ignored.Contains(d.Id)));

        var close = new Button { Content = "Close", Padding = new Thickness(16, 3, 16, 3), IsCancel = true, IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        close.Click += (_, _) => Close();

        var root = new DockPanel { Margin = new Thickness(14, 10, 14, 12) };
        var heading = new TextBlock
        {
            Text = review
                ? $"Your drafts this morning: {drafts.Count}"
                : drafts.Count == 1 ? "You didn't send this" : $"{drafts.Count} emails you didn't send",
            FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        };
        var sub = new TextBlock
        {
            Text = review ? "Every draft in Outlook, ignored ones too. Send, delete or ignore." : "Still in Drafts at the end of the day.",
            Opacity = 0.7, Margin = new Thickness(0, 2, 0, 4), TextWrapping = TextWrapping.Wrap
        };
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(sub, Dock.Top);
        DockPanel.SetDock(close, Dock.Bottom);
        root.Children.Add(heading);
        root.Children.Add(sub);
        root.Children.Add(close);
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;

        SourceInitialized += (_, _) => NativeMethods.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        SizeChanged += (_, _) =>
        {
            var area = WinForms.Screen.FromPoint(WinForms.Cursor.Position).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            Left = area.Right / dpi.DpiScaleX - ActualWidth - 12;
            Top = area.Bottom / dpi.DpiScaleY - ActualHeight - 12;
        };
    }
}
