using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PhoneTransfer.Controls;

public sealed class DeviceFileList : ListView
{
    private readonly DispatcherTimer autoScroll;
    private ScrollViewer? viewer;
    private ScrollContentPresenter? viewport;
    private FrameworkElement? box;
    private Point? origin;
    private double originOffset;
    private int anchor;
    private int lastEnd;
    private bool selecting;
    private ModifierKeys modifiers;
    private HashSet<object> initialSelection = [];

    public DeviceFileList()
    {
        autoScroll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(32) };
        autoScroll.Tick += AutoScrollTick;
        Unloaded += (_, _) => EndSelection();
    }

    public override void OnApplyTemplate()
    {
        EndSelection();
        base.OnApplyTemplate();
        viewer = GetTemplateChild("FileScroll") as ScrollViewer;
        box = GetTemplateChild("FileSelectionBox") as FrameworkElement;
        viewport = null;
    }

    internal bool IsCopyDragSource(DependencyObject? source)
    {
        if (source is null || ContainerFromElement(this, source) is not ListViewItem row)
            return false;
        for (var element = source; element is not null && element != row; element = ParentOf(element))
            if (element is TextBlock or FrameworkElement { Name: "FileIcon" })
                return true;
        return false;

        static DependencyObject? ParentOf(DependencyObject element) => element is Visual
            ? VisualTreeHelper.GetParent(element)
            : (element as FrameworkContentElement)?.Parent;
    }

    internal void RestoreDragSelection(IEnumerable selection) => SetSelectedItems(selection);

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        EndSelection();
        if (viewer is not null && box is not null && Items.Count > 0 && e.ClickCount == 1 &&
            e.OriginalSource is DependencyObject source && !IsCopyDragSource(source))
        {
            viewport = viewer.Template?.FindName("PART_ScrollContentPresenter", viewer) as ScrollContentPresenter;
            if (viewport is not null && new Rect(viewport.RenderSize).Contains(e.GetPosition(viewport)))
            {
                origin = e.GetPosition(viewport);
                originOffset = viewer.VerticalOffset;
                anchor = RowAt(origin.Value.Y);
                modifiers = Keyboard.Modifiers;
                initialSelection = SelectedItems.Cast<object>().ToHashSet();
            }
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if (origin is { } start && viewport is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            var point = e.GetPosition(viewport);
            if (!selecting && (Math.Abs(point.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                               Math.Abs(point.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance) &&
                CaptureMouse())
            {
                selecting = true;
                lastEnd = -1;
                autoScroll.Start();
            }
            if (selecting)
            {
                UpdateSelection(point);
                e.Handled = true;
            }
        }
        base.OnPreviewMouseMove(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (selecting)
        {
            UpdateSelection(e.GetPosition(viewport));
            e.Handled = true;
        }
        EndSelection();
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (selecting && !IsMouseCaptured)
            EndSelection();
        base.OnLostMouseCapture(e);
    }

    protected override void OnItemsSourceChanged(IEnumerable oldValue, IEnumerable newValue)
    {
        EndSelection();
        base.OnItemsSourceChanged(oldValue, newValue);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (selecting && e.Key == Key.Escape)
        {
            SetSelectedItems(initialSelection);
            EndSelection();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void AutoScrollTick(object? sender, EventArgs e)
    {
        if (!selecting || viewer is null || viewport is null)
            return;
        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            EndSelection();
            return;
        }
        var point = Mouse.GetPosition(viewport);
        double edge = Math.Min(24, viewport.ActualHeight / 4);
        double delta = point.Y < edge ? point.Y - edge
            : Math.Max(0, point.Y - (viewport.ActualHeight - edge));
        double target = Math.Clamp(viewer.VerticalOffset + Math.Clamp(delta, -64, 64), 0, viewer.ScrollableHeight);
        if (target != viewer.VerticalOffset)
        {
            viewer.ScrollToVerticalOffset(target);
            viewer.UpdateLayout();
        }
        UpdateSelection(point);
    }

    private void UpdateSelection(Point point)
    {
        if (origin is not { } start || viewer is null || viewport is null || box is null ||
            VisualTreeHelper.GetParent(box) is not Canvas overlay)
            return;

        var from = new Point(start.X, start.Y + originOffset - viewer.VerticalOffset);
        var to = new Point(Math.Clamp(point.X, 0, viewport.ActualWidth), Math.Clamp(point.Y, 0, viewport.ActualHeight));
        var bounds = new Rect(from, to);
        bounds.Intersect(new Rect(viewport.RenderSize));
        if (bounds.IsEmpty)
            box.Visibility = Visibility.Collapsed;
        else
        {
            Point corner = viewport.TranslatePoint(bounds.TopLeft, overlay);
            Canvas.SetLeft(box, corner.X);
            Canvas.SetTop(box, corner.Y);
            box.Width = Math.Max(1, bounds.Width);
            box.Height = Math.Max(1, bounds.Height);
            box.Visibility = Visibility.Visible;
        }

        int end = RowAt(to.Y > from.Y ? to.Y - 0.01 : to.Y);
        if (end == lastEnd)
            return;
        lastEnd = end;
        var range = ItemsInBox(anchor, end);
        if ((modifiers & ModifierKeys.Control) != 0)
        {
            var toggled = new HashSet<object>(initialSelection);
            toggled.SymmetricExceptWith(range);
            SetSelectedItems(toggled);
        }
        else if ((modifiers & ModifierKeys.Shift) != 0)
            SetSelectedItems(initialSelection.Union(range));
        else
            SetSelectedItems(range);
    }

    private IEnumerable<object> ItemsInBox(int start, int end)
    {
        int first = Math.Min(start, end);
        int last = Math.Min(Items.Count - 1, Math.Max(start, end));
        for (int index = first; index <= last; index++)
            yield return Items[index];
    }

    private int RowAt(double y)
    {
        if (viewport is null || viewer?.Content is not ItemsPresenter presenter ||
            VisualTreeHelper.GetChildrenCount(presenter) == 0 || VisualTreeHelper.GetChild(presenter, 0) is not Panel panel)
            return Items.Count;

        foreach (var item in panel.Children.OfType<ListViewItem>())
        {
            int index = ItemContainerGenerator.IndexFromContainer(item);
            if (index < 0)
                continue;
            var bottom = item.TranslatePoint(new Point(0, item.ActualHeight), viewport).Y;
            if (y < bottom)
                return index;
        }
        return Items.Count;
    }

    private void EndSelection()
    {
        bool release = selecting && IsMouseCaptured;
        selecting = false;
        origin = null;
        initialSelection.Clear();
        autoScroll.Stop();
        if (box is not null)
            box.Visibility = Visibility.Collapsed;
        if (release)
            ReleaseMouseCapture();
    }
}
