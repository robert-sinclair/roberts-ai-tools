using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using rNotice.Core.Items;

namespace rNotice.Agent;

/// <summary>
/// The ticket queue (phase 1). Works on a copy: dragging, moving and removing change nothing
/// until Save (or Enqueue); Cancel or Esc leaves the queue as it was. Opened from an item that
/// mentions a case, it shows that ticket highlighted: new at the bottom, or, if the case is
/// already queued, its existing entry. Either way Enqueue marks the item Enqueued.
/// </summary>
public partial class TicketQueueWindow : Window
{
    private readonly AgentHost _host;
    private readonly QueuedTicket? _pending;
    private List<QueuedTicket> _queue;

    private sealed record Row(int Index, QueuedTicket Ticket, bool IsPending)
    {
        public string Slot => $"#{Index + 1}";
        public string CaseNumber => Ticket.CaseNumber;
        public string Title => Ticket.Title;
        public string Meta => $"{Display.TicketStatusLabel(Ticket.Status)} · added {Ticket.AddedUtc.ToLocalTime():MMM d}" +
                              (Ticket.ItemIds.Count > 1 ? $" · {Ticket.ItemIds.Count} items" : "");
    }

    internal TicketQueueWindow(AgentHost host, IReadOnlyList<QueuedTicket> queue, QueuedTicket? pending)
    {
        _host = host;
        _pending = pending;
        InitializeComponent();

        var already = pending is null ? -1 : TicketQueue.IndexOf(queue, pending.CaseNumber);
        _queue = pending is null ? queue.ToList() : TicketQueue.Enqueue(queue, pending);

        if (pending is null)
        {
            Heading.Text = queue.Count == 0 ? "The ticket queue is empty" : $"Ticket queue · {queue.Count} ticket(s)";
            Hint.Text = "Drag a ticket, or use Move up and Move down, to change the order. Q on a mail or chat that mentions a case adds it.";
            SaveButton.Content = "Save";
        }
        else
        {
            Heading.Text = $"Queue case {pending.CaseNumber}: {pending.Title}";
            Hint.Text = already >= 0
                ? $"Case {pending.CaseNumber} is already in the queue at #{already + 1}, highlighted. Drag it to a new slot if you like. Enqueue adds this item to that entry."
                : "Added at the bottom, highlighted. Drag it up if it's more urgent, then press Enqueue.";
            SaveButton.Content = "Enqueue";
            SaveButton.ToolTip = "Saves the order, and moves the item to Done as Enqueued";
        }

        Render(selectCase: pending?.CaseNumber);
    }

    private void Render(string? selectCase = null)
    {
        var rows = _queue.Select((t, i) => new Row(i, t, t.CaseNumber == _pending?.CaseNumber)).ToList();
        Tickets.ItemsSource = rows;
        if (selectCase is not null && rows.FirstOrDefault(r => r.CaseNumber == selectCase) is { } row)
        {
            Tickets.SelectedItem = row;
            Tickets.ScrollIntoView(row);
        }
        OnSelection(this, null!);
    }

    private Row? Selected => Tickets.SelectedItem as Row;

    private void OnSelection(object sender, SelectionChangedEventArgs e)
    {
        RemoveButton.IsEnabled = Selected is { IsPending: false };
        PlanButton.IsEnabled = Selected is { IsPending: false };
        OpenButton.IsEnabled = !string.IsNullOrEmpty(Selected?.Ticket.CaseUrl);
    }

    private void MoveSelected(int step)
    {
        if (Selected is not { } row) return;
        _queue = TicketQueue.Move(_queue, row.Index, row.Index + step);
        Render(row.CaseNumber);
    }

    private void OnUp(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void OnDown(object sender, RoutedEventArgs e) => MoveSelected(+1);

    /// <summary>The ticket being enqueued can't be removed here: Cancel does that.</summary>
    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsPending: false } row) return;
        _queue = TicketQueue.Remove(_queue, row.CaseNumber);
        Render(_queue.Count == 0 ? null : _queue[Math.Min(row.Index, _queue.Count - 1)].CaseNumber);
    }

    private void OnOpen(object sender, RoutedEventArgs e) => AgentHost.OpenLink(Selected?.Ticket.CaseUrl);

    private void OnDoubleClick(object sender, MouseButtonEventArgs e) => OnOpen(sender, e);

    /// <summary>
    /// A task for the selected ticket. The ticket being enqueued isn't saved yet, so it can't be
    /// planned here: Enqueue first.
    /// </summary>
    private void OnPlan(object sender, RoutedEventArgs e)
    {
        if (Selected is { IsPending: false } row) _host.PlanTicket(row.CaseNumber, this);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var enqueued = _pending is null ? null : _queue.First(t => t.CaseNumber == _pending.CaseNumber) with { ItemIds = _pending.ItemIds };
        _host.SaveTicketQueue(_queue, enqueued);
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnKey(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        switch (e.Key)
        {
            case Key.Up when ctrl: MoveSelected(-1); break;
            case Key.Down when ctrl: MoveSelected(+1); break;
            case Key.Delete: OnRemove(sender, e); break;
            case Key.P when Keyboard.Modifiers == ModifierKeys.None: OnPlan(sender, e); break;
            case Key.Enter when Selected is not null && !ctrl && Keyboard.Modifiers == ModifierKeys.None &&
                                !string.IsNullOrEmpty(Selected.Ticket.CaseUrl) && _pending is null:
                OnOpen(sender, e);
                break;
            default: return;
        }
        e.Handled = true;
    }

    // ── Drag to reorder ─────────────────────────────────────────────────────────────────────

    private Point _downAt;
    private Row? _downRow;

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _downAt = e.GetPosition(Tickets);
        _downRow = RowAt(e.OriginalSource);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_downRow is null || e.LeftButton != MouseButtonState.Pressed) return;
        var moved = e.GetPosition(Tickets) - _downAt;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var row = _downRow;
        _downRow = null;
        DragDrop.DoDragDrop(Tickets, new DataObject(typeof(Row), row), DragDropEffects.Move);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(Row)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Dropped on a row: it takes that row's slot. Below the last row: to the bottom.</summary>
    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(Row)) is not Row dragged) return;
        var target = RowAt(e.OriginalSource);
        var to = target?.Index ?? _queue.Count - 1;
        _queue = TicketQueue.Move(_queue, dragged.Index, to);
        Render(dragged.CaseNumber);
        e.Handled = true;
    }

    private Row? RowAt(object source)
    {
        for (var d = source as DependencyObject; d is not null && d != Tickets;
             d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ListBoxItem { Content: Row row }) return row;
        return null;
    }
}
