using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// Settings and History share one renderer. Build just the selected surface:
/// a shortcut belongs to a context, not to every window with a similar action.
/// </summary>
internal static class KeyMapCard
{
    public static FrameworkElement Build(params KeySurface[] surfaces)
    {
        if (surfaces.Length == 0)
            surfaces = [KeySurface.Bar, KeySurface.Library, KeySurface.TranslationLog, KeySurface.ReverseInput, KeySurface.Settings];
        var host = new StackPanel();
        var tabs = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var content = new ContentControl { Focusable = false, IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        host.Children.Add(tabs);
        host.Children.Add(content);
        foreach (var surface in surfaces)
        {
            var tab = new RadioButton
            {
                Content = KeyMap.SurfaceName(surface), Tag = surface,
                Padding = new Thickness(8, 0, 8, 0), MinHeight = 32,
            };
            tab.SetResourceReference(FrameworkElement.StyleProperty, "KindTab");
            AutomationProperties.SetName(tab, KeyMap.SurfaceName(surface) + "快捷键");
            tab.Checked += (_, _) => content.Content = Rows(surface);
            tabs.Children.Add(tab);
        }
        ((RadioButton)tabs.Children[0]).IsChecked = true;
        return host;
    }

    private static StackPanel Rows(KeySurface surface)
    {
        var list = new StackPanel();
        var guidance = surface switch
        {
            KeySurface.Bar => "挑选时直接按字母；搜索时按 Ctrl + 字母。有选区时 Ctrl+C 只复制选区。输入查询时，空格和左右键留给搜索。",
            KeySurface.Library => "在列表中按字母执行操作。搜索框按 Enter 先进入列表，再按一次复制。Esc 逐层退出，不关窗。",
            KeySurface.TranslationLog => "列表中区分原文和译文。搜索框按 Enter 先进入列表；拖选译文时 Ctrl+C 只复制选区。",
            KeySurface.ReverseInput => "普通翻译停笔后自动开始。只想离线找表达，请在输入前先进入查找。",
            _ => "全局快捷键和注册状态见上方。录制时按 Esc 取消，未注册的组合键不会生效。",
        };
        var intro = Caption(guidance);
        intro.Margin = new Thickness(0, 0, 0, 8);
        list.Children.Add(intro);

        foreach (var row in KeyMap.ForSurface(surface))
        {
            var key = KeyMap.EffectiveKey(row, surface)!;
            var grid = new Grid { Tag = row, Margin = new Thickness(0, 5, 0, 5) };
            AutomationProperties.SetName(grid, $"{row.Name}：{key}");
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (row.Glyph is { Length: > 0 })
            {
                var icon = new TextBlock
                {
                    Text = SettingsCardView.GlyphOf(row.Glyph),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                icon.SetResourceReference(TextElement.FontFamilyProperty, "Font.Icon");
                icon.SetResourceReference(TextElement.FontSizeProperty, "Size.IconS");
                icon.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
                AutomationProperties.SetName(icon, row.Name);
                Grid.SetColumn(icon, 0);
                grid.Children.Add(icon);
            }

            var name = new TextBlock
            {
                Text = row.Name,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            name.SetResourceReference(TextElement.FontSizeProperty, "Type.Body");
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);

            var keys = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            AppendKeys(keys, key);
            Grid.SetColumn(keys, 2);
            grid.Children.Add(keys);

            if (row.Condition is { Length: > 0 })
            {
                var condition = Caption(row.Condition);
                condition.Margin = new Thickness(0, 2, 0, 0);
                Grid.SetColumn(condition, 1);
                Grid.SetColumnSpan(condition, 2);
                Grid.SetRow(condition, 1);
                grid.Children.Add(condition);
            }

            list.Children.Add(grid);
        }

        return list;
    }

    private static TextBlock Caption(string text)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        return label;
    }

    private static void AppendKeys(StackPanel host, string key)
    {
        foreach (var chord in key.Split(" / "))
        {
            if (host.Children.Count > 0)
            {
                var or = Caption("或");
                or.Margin = new Thickness(5, 0, 7, 0);
                or.VerticalAlignment = VerticalAlignment.Center;
                host.Children.Add(or);
            }
            foreach (var chip in KeyMap.Chips(chord))
            {
                var cap = new ContentControl { Content = chip, VerticalAlignment = VerticalAlignment.Center };
                cap.SetResourceReference(FrameworkElement.StyleProperty, "KeyCap");
                cap.Margin = new Thickness(0, 0, 2, 0);
                host.Children.Add(cap);
            }
        }
    }
}
