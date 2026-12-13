using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Shiyu.Core;
using static Shiyu.App.Tests.StaHost;

namespace Shiyu.App.Tests;

[Collection(nameof(StaHost))]
public sealed class ControlLayoutTests(StaHost ui)
{
    private static Rect Bounds(FrameworkElement child, FrameworkElement root) =>
        child.TransformToAncestor(root).TransformBounds(new Rect(child.RenderSize));

    [Fact]
    public Task A_long_template_menu_stays_bounded_and_exposes_the_selected_template() => ui.Run(() =>
    {
        var requested = new List<PromptTemplate>();
        var choices = PromptTemplates.BuiltIn.Concat(Enumerable.Range(0, 26).Select(index =>
            new PromptTemplate($"fixture-{index}", new string('字', 42) + index, PromptTemplateKind.Rewrite, "fixture"))).ToArray();
        var menu = TemplateMenu.Build(choices, choices[4].Id, requested.Add);
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.InRange(menu.DesiredSize.Width, 200, 340);
        Assert.InRange(menu.DesiredSize.Height, 100, 380);
        Layout(menu, 280);
        var scroll = Assert.Single(Visuals<ScrollViewer>(menu));
        Assert.True(scroll.ScrollableHeight > 0);
        var rows = Visuals<Button>(menu).Where(b => b.Tag is PromptTemplate).ToArray();
        Assert.Equal(choices.Length, rows.Length);
        Assert.Empty(requested);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var item = choices[i];
            Assert.Same(item, row.Tag);
            var kind = item.Kind == PromptTemplateKind.Rewrite ? "改写" : "翻译";
            Assert.Equal($"{item.Name}（{kind}）", AutomationProperties.GetName(row));
            var cells = Assert.IsType<DockPanel>(row.Content).Children.Cast<TextBlock>().ToArray();
            Assert.Equal(kind, cells[0].Text);
            Assert.Equal(i == 4, cells[1].Text.StartsWith('✓'));
            Assert.Equal(i == 4 ? "已选中" : "", AutomationProperties.GetItemStatus(row));
            Assert.True(Bounds(cells[1], row).Right <= Bounds(cells[0], row).Left + 1);
            if (i >= 4) Assert.Equal(item.Name, row.ToolTip);
        }
        rows[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(choices[^1], Assert.Single(requested));
    });

    [Fact]
    public Task No_template_gets_a_checkmark_for_a_deleted_selection() => ui.Run(() =>
    {
        var menu = TemplateMenu.Build(PromptTemplates.BuiltIn, "removed", _ => throw new InvalidOperationException());
        Layout(menu, 290);
        var rows = Visuals<Button>(menu).Where(b => b.Tag is PromptTemplate).ToArray();
        Assert.Equal(PromptTemplates.BuiltIn.Count, rows.Length);
        Assert.All(rows, row => Assert.DoesNotContain(Visuals<TextBlock>(row), t => t.Text.StartsWith('✓')));
    });

    [Theory]
    [InlineData("bar.text-lines")]
    [InlineData("bar.image-height")]
    [InlineData("bar.file-count")]
    [InlineData("look.preview-hover")]
    [InlineData("store.auto-backup-keep")]
    [InlineData("store.retention-days")]
    public Task Numeric_editor_reserves_its_unit_even_while_typing_a_long_value(string id) => ui.Run(() =>
    {
        var item = SettingsSchema.Find(id)!;
        var box = new NumberBox { Width = 110, Unit = item.Unit!, Text = item.Max.ToString("0") };
        Layout(box, 110);
        var label = Assert.IsType<TextBlock>(box.Template.FindName("UnitLabel", box));
        var input = Assert.IsType<ScrollViewer>(box.Template.FindName("PART_ContentHost", box));
        Assert.Equal(item.Unit, label.Text);
        Assert.True(label.ActualWidth > 0);
        box.Text = "12345678901234567890";
        Layout(box, 110);
        Assert.True(Bounds(input, box).Right <= Bounds(label, box).Left);
        Assert.True(Bounds(label, box).Right <= box.ActualWidth);
        box.Unit = "";
        Layout(box, 110);
        Assert.Equal(Visibility.Collapsed, label.Visibility);
    });

    [Theory]
    [InlineData(320)]
    [InlineData(475)]
    [InlineData(476)]
    [InlineData(620)]
    public Task Every_settings_description_has_room_above_or_next_to_its_editor(int width) => ui.Run(() =>
    {
        var items = SettingsSchema.Tree.SelectMany(page => page.Sections).SelectMany(s => s.Items);
        foreach (var item in items.Where(item => item.Hint is { Length: > 0 }))
        {
            // Size a known editor footprint to isolate the card's own grid.
            var editor = new TextBox { Width = 110 };
            var card = SettingsCardView.Create(item, editor);
            Layout(card.Root, width);
            Layout(card.Root, width);
            var hint = Assert.Single(Visuals<TextBlock>(card.Root), t => t.Text == item.Hint);
            Assert.Equal(item.Label, AutomationProperties.GetName(editor));
            Assert.Equal(TextWrapping.Wrap, hint.TextWrapping);
            Assert.Equal(TextTrimming.None, hint.TextTrimming);
            var copy = Bounds(hint, card.Root);
            var input = Bounds(editor, card.Root);
            Assert.True(copy is { Width: > 0, Height: > 0 } && copy.Bottom <= card.Root.ActualHeight + 1, item.Id);
            Assert.True(input.Right <= card.Root.ActualWidth + 1 && input.Bottom <= card.Root.ActualHeight + 1, item.Id);
            Assert.True(width < SettingsCardView.WrapThreshold || item.FullBleed
                ? copy.Bottom <= input.Top + 1 : copy.Right <= input.Left + 1, item.Id);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Card_errors_reflow_and_clear_without_hiding_the_editor(bool subrow) => ui.Run(() =>
    {
        var editor = new TextBox { Width = 155 };
        var card = subrow ? SettingsCardView.CreateSub("子项标题", editor)
            : SettingsCardView.Create("主项", "保留完整说明", "E713", editor);
        Layout(card.Root, 340);
        Layout(card.Root, 340);
        var initial = card.Root.ActualHeight;
        var message = new string('错', 90);
        card.ShowError(message);
        Layout(card.Root, 340);
        var error = Assert.Single(Visuals<TextBlock>(card.Root), text => text.Text == message);
        Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(error));
        Assert.True(card.Root.ActualHeight > initial);
        Assert.False(Bounds(editor, card.Root).IntersectsWith(Bounds(error, card.Root)));
        Assert.Equal(subrow ? "子项标题" : "主项", AutomationProperties.GetName(editor));
        card.ClearError();
        Layout(card.Root, 340);
        Assert.Equal(initial, card.Root.ActualHeight, 1);
        Assert.Equal(Visibility.Collapsed, ((UIElement)error.Parent).Visibility);
    });

    [Fact]
    public Task Segmented_choice_and_toggle_follow_without_emitting_an_extra_edit() => ui.Run(() =>
    {
        var current = new AppSettings { TargetLanguage = "Italian" };
        var state = new ItemState();
        var calls = 0;
        var panel = ItemEditors.Segmented(SettingsSchema.Find("theme")!, current, state, _ => calls++);
        Layout(panel, 290);
        var buttons = Visuals<ToggleButton>(panel).ToArray();
        Assert.Equal(3, buttons.Length);
        Assert.True(buttons[0].IsChecked);
        buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, state.Choice);
        Assert.True(buttons[2].IsChecked);
        Assert.Equal(1, calls);
        var choice = Assert.IsType<ComboBox>(ItemEditors.Choice(SettingsSchema.Find("service.target-language")!,
            current, state, LanguageOptions.ToDisplay, LanguageOptions.ToValue, () => calls++));
        Assert.Equal("Italian", ((ComboBoxItem)choice.SelectedItem).Content);
        var toggle = ItemEditors.ToggleSwitch(SettingsSchema.Find("record.images")!, current, state, () => calls++);
        state.Following = true;
        choice.SelectedIndex = 2;
        toggle.IsChecked = false;
        Assert.Equal(1, calls);
        state.Following = false;
        toggle.IsChecked = true;
        Assert.Equal("1", state.Text);
        choice.SelectedIndex = 0;
        Assert.Equal("Italian", state.Text);
        Assert.Equal(3, calls);
    });

    [Theory]
    [InlineData(0, "\uE946")]
    [InlineData(1, "\uE73E")]
    [InlineData(2, "\uE7BA")]
    [InlineData(3, "\uE783")]
    public Task Information_bar_preserves_severity_message_and_close_button(int severity, string glyph) => ui.Run(() =>
    {
        var bar = new InfoBar { Title = "提示", Message = new string('文', 90), Severity = (InfoBarSeverity)severity };
        Layout(bar, 280);
        var peer = UIElementAutomationPeer.CreatePeerForElement(bar)!;
        Assert.Equal(AutomationControlType.Text, peer.GetAutomationControlType());
        Assert.Equal("", peer.GetName()); // no visible presentation source
        var mark = Assert.IsType<TextBlock>(bar.Template.FindName("Glyph", bar));
        Assert.Equal(glyph, mark.Text);
        var message = Assert.Single(Visuals<TextBlock>(bar), text => text.Text == bar.Message);
        var close = Assert.IsType<Button>(bar.Template.FindName("PART_CloseButton", bar));
        Assert.Equal("关闭", AutomationProperties.GetName(close));
        Assert.True(message.ActualHeight > 30);
        Assert.True(Bounds(message, bar).Right <= Bounds(close, bar).Left);
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout(bar, 280);
        Assert.False(bar.IsOpen);
        Assert.Equal(0, bar.DesiredSize.Height);
        bar.IsClosable = false;
        bar.IsOpen = true;
        Layout(bar, 280);
        Assert.Equal(Visibility.Collapsed, close.Visibility);
        close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(bar.IsOpen);
        bar.Message = "  ";
        Assert.False(bar.IsOpen);
    });

    [Fact]
    public Task A_retired_close_button_cannot_dismiss_the_replacement_notice() => ui.Run(() =>
    {
        var bar = new InfoBar { Message = "old" };
        Layout(bar, 320);
        var old = Assert.IsType<Button>(bar.Template.FindName("PART_CloseButton", bar));
        bar.Template = null;
        Layout(bar, 320);
        bar.ClearValue(Control.TemplateProperty);
        bar.Message = "new";
        Layout(bar, 320);
        Assert.NotNull(bar.Template);
        var live = Assert.IsType<Button>(bar.Template.FindName("PART_CloseButton", bar));
        Assert.NotSame(old, live);
        old.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(bar.IsOpen);
        live.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(bar.IsOpen);
    });
}
