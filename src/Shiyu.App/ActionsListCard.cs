using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 悬停动作清单（§5.1「窄条」页）：从逗号分隔的字符串换成一列可拖动排序、
/// 带开关的行。按显示顺序保存启用项；在本窗内重新开启时保留原位置。
/// 每一次拖放与开关都即时落盘。
/// </summary>
internal sealed partial class ActionsListCard
{
    private const string DragGlyph = "\uE700";

    private readonly Func<IReadOnlyList<string>, bool> _commit;
    private readonly StackPanel _list = new();
    private IReadOnlyList<string> _saved = [];
    private Action? _cancelDrag;

    public FrameworkElement Element { get; }

    public ActionsListCard(AppSettings baseline, Func<IReadOnlyList<string>, bool> commit)
    {
        _commit = commit;
        Follow(baseline);
        Element = Build();
    }

    public void Follow(AppSettings settings)
    {
        _cancelDrag?.Invoke();
        _saved = HoverActions.Sanitise(settings.BarActions);
        // A successful toggle broadcasts synchronously. Do not replace
        // the focused control when it already shows the committed state.
        if (!Enabled().SequenceEqual(_saved)) Restore();
        else UpdateLastAction();
    }

    private void Restore()
    {
        _list.Children.Clear();
        foreach (var id in _saved) _list.Children.Add(Row(id, true));
        foreach (var id in HoverActions.All.Except(_saved)) _list.Children.Add(Row(id, false));
        UpdateLastAction();
    }

    private static CheckBox Toggle(Border row) => ((Grid)row.Child).Children.OfType<CheckBox>().Single();

    private string[] Enabled() => [.. _list.Children.OfType<Border>()
        .Where(row => Toggle(row).IsChecked == true).Select(row => (string)row.Tag)];

    private void UpdateLastAction()
    {
        foreach (var row in _list.Children.OfType<Border>())
        {
            var toggle = Toggle(row);
            toggle.IsEnabled = _saved.Count > 1 || toggle.IsChecked != true;
            toggle.ToolTip = toggle.IsEnabled ? null : "至少保留一个动作。先开启其他动作，再关闭这一项。";
            ToolTipService.SetShowOnDisabled(toggle, true);
        }
    }

    private FrameworkElement Build()
    {
        var host = new StackPanel();
        host.Children.Add(_list);

        var note = new TextBlock
        {
            Text = "拖动左侧按钮调整顺序，至少保留一个动作。悬停某条记录时，不适用的动作会自动隐藏。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        note.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        note.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        host.Children.Add(note);

        return host;
    }

    private Border Row(string id, bool on)
    {
        var label = new TextBlock
        {
            Text = HoverActions.Name(id),
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextElement.FontSizeProperty, "Type.Body");
        label.SetResourceReference(TextBlock.ForegroundProperty, on ? "Brush.Text" : "Brush.TextTertiary");

        var toggle = new CheckBox
        {
            IsChecked = on,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(toggle, HoverActions.Name(id));
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "ToggleSwitch");
        toggle.Checked += (_, _) =>
        {
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            if (BelongsToList()) Save();
        };
        toggle.Unchecked += (_, _) =>
        {
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
            if (BelongsToList()) Save();
        };

        bool BelongsToList() => _list.IsAncestorOf(toggle);

        var handle = new TextBlock
        {
            Text = DragGlyph,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "拖动调整顺序",
        };
        handle.SetResourceReference(TextElement.FontFamilyProperty, "Font.Icon");
        handle.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        handle.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
        handle.Margin = new Thickness(0, 0, 10, 0);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(handle, 0);
        grid.Children.Add(handle);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        Grid.SetColumn(toggle, 2);
        grid.Children.Add(toggle);

        var row = new Border
        {
            Child = grid,
            Padding = new Thickness(4, 3, 4, 3),
            Tag = id,
        };

        // 拖动排序：句柄按下后按行中线换位，松手提交。
        handle.MouseLeftButtonDown += (_, e) => BeginDrag(row, e);
        return row;
    }

    private void BeginDrag(Border row, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_cancelDrag is not null || !Mouse.Capture(_list)) return;

        void Move(object sender, MouseEventArgs args) => MoveRow(row, args.GetPosition(_list).Y);

        void Detach()
        {
            _cancelDrag = null;
            _list.MouseMove -= Move;
            _list.MouseLeftButtonUp -= Up;
            _list.LostMouseCapture -= Lost;
            if (Mouse.Captured == _list) Mouse.Capture(null);
        }

        void Lost(object sender, MouseEventArgs args)
        {
            Detach();
            Restore();
        }

        void Up(object sender, MouseButtonEventArgs args)
        {
            Detach();
            Save();
        }

        _cancelDrag = Detach;
        _list.MouseMove += Move;
        _list.MouseLeftButtonUp += Up;
        _list.LostMouseCapture += Lost;
    }

    private void MoveRow(Border row, double y)
    {
        var target = RowAt(y);
        if (target is null || target == row || !_list.Children.Contains(row)) return;
        var to = _list.Children.IndexOf(target);
        _list.Children.Remove(row);
        _list.Children.Insert(to, row);
    }

    private Border? RowAt(double y)
        => _list.Children.OfType<Border>()
            .FirstOrDefault(child =>
            {
                var position = child.TransformToAncestor(_list).Transform(new Point(0, 0));
                return y >= position.Y && y <= position.Y + child.ActualHeight;
            });

    // The visible order is the only order. Maintaining a second list used
    // to move a downward-dragged action one position short on disk.
    private void Save()
    {
        var ordered = Enabled();
        if (ordered.SequenceEqual(_saved)) return;
        if (ordered.Length == 0 || !_commit(ordered)) Restore();
    }
}
