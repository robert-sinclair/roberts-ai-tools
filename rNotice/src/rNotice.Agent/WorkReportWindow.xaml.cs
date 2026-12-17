using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using rNotice.Core.Scheduling;
using WinForms = System.Windows.Forms;

namespace rNotice.Agent;

/// <summary>
/// The work report's question (P2.7): one line per half hour still to report, each starting with
/// what rNotice suggests. Log writes them, Skip drops them, Later (or closing it) asks again in
/// ten minutes. There's only ever one; a new mark adds its line to the open window.
/// </summary>
internal sealed partial class WorkReportWindow : Window
{
    private sealed record Line(ReportSlot Slot, TextBox Box, IReadOnlyList<string> Suggestions, FrameworkElement Root);

    private readonly AgentHost _host;
    private readonly List<Line> _lines = [];
    private readonly bool _test;
    private bool _answered;

    /// <param name="test">From the Dev view: rows are marked Test, nothing is marked answered,
    /// and closing it doesn't hold off the real question.</param>
    public WorkReportWindow(AgentHost host, bool test = false)
    {
        _host = host;
        _test = test;
        InitializeComponent();
        if (test) Title = "rNotice work report (test)";
        SourceInitialized += (_, _) => NativeMethods.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        SizeChanged += (_, _) => PlaceBottomRight();
        Closing += (_, _) => { if (!_answered && !_test) _host.ReportLaterPressed(); };
    }

    /// <summary>Shows these half hours, keeping what's already typed for any still listed.</summary>
    public void Ask(IReadOnlyList<(ReportSlot Slot, IReadOnlyList<ReportSuggestion> Suggestions)> slots)
    {
        foreach (var gone in _lines.Where(l => !slots.Any(s => s.Slot == l.Slot)).ToList())
        {
            Lines.Children.Remove(gone.Root);
            _lines.Remove(gone);
        }
        foreach (var (slot, suggestions) in slots.Where(s => !_lines.Any(l => l.Slot == s.Slot)))
            AddLine(slot, suggestions);

        Heading.Text = _lines.Count == 1
            ? $"What did you work on, {_host.Slot(_lines[0].Slot)}?"
            : $"What did you work on? {_lines.Count} half hours";
        SameButton.Visibility = _lines.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        if (!IsVisible)
        {
            Show();
            PlaceBottomRight();
        }
        _ = LoadDraftsAsync();
    }

    /// <summary>
    /// The unsent email check rides along (0.16.0): every time this window asks, Drafts are read
    /// fresh and any you forgot to send are listed under the question.
    /// </summary>
    private async Task LoadDraftsAsync()
    {
        var drafts = await _host.UnsentDraftsAsync();
        if (!IsLoaded) return;
        DraftsList.Children.Clear();
        foreach (var d in drafts) DraftsList.Children.Add(DraftRow.Build(_host, d, ignored: false));
        DraftsHeading.Text = drafts.Count == 1 ? "✉ An email you didn't send" : $"✉ {drafts.Count} emails you didn't send";
        DraftsPanel.Visibility = drafts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddLine(ReportSlot slot, IReadOnlyList<ReportSuggestion> suggestions)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(new TextBlock { Text = _host.Slot(slot), Opacity = 0.75 });

        var box = new TextBox { Text = WorkReport.DefaultText(suggestions), Padding = new Thickness(3, 2, 3, 2), Margin = new Thickness(0, 2, 0, 0) };
        panel.Children.Add(box);

        // Each suggestion as a button, when there's more than the one already filled in.
        var texts = suggestions.Select(s => s.Text).ToList();
        if (texts.Count > 1 || (texts.Count == 1 && box.Text != texts[0]))
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var text in texts)
            {
                var button = new Button
                {
                    Content = text.Length > 48 ? text[..47] + "…" : text, ToolTip = text,
                    Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(0, 0, 6, 4), FontSize = 12
                };
                button.Click += (_, _) => { box.Text = text; box.Focus(); box.CaretIndex = box.Text.Length; };
                wrap.Children.Add(button);
            }
            panel.Children.Add(wrap);
        }

        // Shown in the order they happened, whenever each came in.
        var at = _lines.Count(l => l.Slot.StartUtc < slot.StartUtc);
        _lines.Insert(at, new Line(slot, box, [.. texts, WorkReport.DefaultText(suggestions)], panel));
        Lines.Children.Insert(at, panel);
    }

    private void OnLog(object sender, RoutedEventArgs e)
    {
        if (_test)
        {
            _host.LogTestReport(_lines.Select(l => (l.Slot, l.Box.Text)).ToList());
            Log.Info("Work report: test row logged");
            Finish();
            return;
        }
        _host.LogReport(_lines.Select(l => (l.Slot, l.Box.Text,
            l.Suggestions.Contains(l.Box.Text.Trim()) ? WorkReport.Suggested : WorkReport.Typed)).ToList());
        Log.Info($"Work report: logged {string.Join(", ", _lines.Where(l => l.Box.Text.Trim().Length > 0).Select(l => _host.Slot(l.Slot)))}");
        Finish();
    }

    private void OnSkip(object sender, RoutedEventArgs e)
    {
        if (_test) { Finish(); return; }
        _host.LogReport(_lines.Select(l => (l.Slot, "", WorkReport.Typed)).ToList());
        Log.Info($"Work report: skipped {string.Join(", ", _lines.Select(l => _host.Slot(l.Slot)))}");
        Finish();
    }

    private void OnLater(object sender, RoutedEventArgs e) => Close();   // Closing counts it as Later

    private void OnSameForAll(object sender, RoutedEventArgs e)
    {
        if (_lines.Count == 0) return;
        foreach (var line in _lines.Skip(1)) line.Box.Text = _lines[0].Box.Text;
    }

    private void Finish()
    {
        _answered = true;
        Close();
    }

    /// <summary>Bottom right of the monitor with the mouse, inside its working area.</summary>
    private void PlaceBottomRight()
    {
        var area = WinForms.Screen.FromPoint(WinForms.Cursor.Position).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = area.Right / dpi.DpiScaleX - ActualWidth - 12;
        Top = area.Bottom / dpi.DpiScaleY - ActualHeight - 12;
    }
}
