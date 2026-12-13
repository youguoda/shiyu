using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>在已有的说明行解释命中。只为已实现的结果构建行内元素，复制和拖动仍读取原条目。</summary>
internal sealed class SearchHintText : TextBlock
{
    public static readonly DependencyProperty HitsProperty = DependencyProperty.Register(
        nameof(Hits), typeof(IReadOnlyList<SearchHighlight>), typeof(SearchHintText),
        new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty FallbackProperty = DependencyProperty.Register(
        nameof(Fallback), typeof(string), typeof(SearchHintText), new PropertyMetadata(null, Changed));

    public IReadOnlyList<SearchHighlight>? Hits
    {
        get => (IReadOnlyList<SearchHighlight>?)GetValue(HitsProperty);
        set => SetValue(HitsProperty, value);
    }

    public string? Fallback
    {
        get => (string?)GetValue(FallbackProperty);
        set => SetValue(FallbackProperty, value);
    }

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var label = (SearchHintText)sender;
        if (label.Hits is not { Count: > 0 } hits)
        {
            label.Text = label.Fallback ?? string.Empty;
            return;
        }
        if (e.Property == FallbackProperty) return;

        label.Inlines.Clear();
        foreach (var hit in hits)
        {
            var separator = label.Inlines.Count == 0 ? "" : "  ·  ";
            label.Inlines.Add(new Run($"{separator}{hit.Field}：{hit.Before}"));
            var word = new Run(hit.Value) { TextDecorations = System.Windows.TextDecorations.Underline };
            word.SetResourceReference(TextElement.FontWeightProperty, "Weight.Emphasis");
            word.SetResourceReference(TextElement.ForegroundProperty, "Brush.Accent");
            label.Inlines.Add(word);
            if (hit.After.Length != 0) label.Inlines.Add(new Run(hit.After));
        }
    }
}
