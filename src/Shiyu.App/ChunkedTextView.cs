using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 大文本只读分块视图（10WH preview-bigtext）：把整篇文本按
/// <see cref="TextChunks"/> 切成若干块，每块一个 <see cref="TextBlock"/>，
/// 交给内置的 <see cref="VirtualizingStackPanel"/> 按像素回收虚拟化——
/// 首屏只排可见的几块（约 1–2 KB/块），滚动到哪排到哪。
///
/// 视觉与原来的整篇 <c>TextBody</c> 一致：Type.Content 字号、Line.Content
/// 行高、BlockLineHeight、Brush.Text 前景、自动换行，块间无额外间距。
/// 字体/字号用资源引用，设置里改内容字号时随主题字典一起生效。
///
/// 控件自身不聚焦、不参与 Tab 导航（预览窗永不激活）；滚轮由内部
/// ScrollViewer 处理。它不管理文本：调用方给它 <see cref="ItemsSource"/>
/// （<see cref="TextChunks.Display"/> 的结果）和空值清空。
/// </summary>
internal sealed class ChunkedTextView : ItemsControl
{
    public ChunkedTextView()
    {
        Focusable = false;
        IsTabStop = false;

        // ItemsControl 默认模板没有滚动容器；这里自带一个 ScrollViewer 包住
        // ItemsPresenter，CanContentScroll=true 让虚拟化面板按项（像素滚动时
        // 按估计高度）布局，只实例化视口附近的行。
        var template = new ControlTemplate(typeof(ItemsControl));
        var scroller = new FrameworkElementFactory(typeof(ScrollViewer), "PART_Scroll");
        scroller.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroller.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroller.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroller.SetValue(ScrollViewer.FocusableProperty, false);
        scroller.SetValue(ScrollViewer.PaddingProperty, new Thickness(0));
        scroller.SetValue(ScrollViewer.BackgroundProperty, Brushes.Transparent);
        scroller.SetValue(ScrollViewer.BorderThicknessProperty, new Thickness(0));
        scroller.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        template.VisualTree = scroller;
        Template = template;

        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
    }

    /// <summary>内部滚动容器（模板应用后可用）；滚动复位与测试用。</summary>
    internal ScrollViewer? Viewer => Template?.FindName("PART_Scroll", this) as ScrollViewer;

    /// <summary>
    /// 填入要显示的块（<see cref="TextChunks.Display"/> 的结果），并把滚动位置复位到顶部。
    /// 传 null 或空集合即清空。
    /// </summary>
    internal void Show(IReadOnlyList<string>? chunks)
    {
        ItemsSource = chunks is { Count: > 0 } ? chunks : null;
        ApplyTemplate();
        Viewer?.ScrollToTop();
    }

    /// <summary>清空所有块（收起/换卡时调用，释放容器与文本引用）。</summary>
    internal void Clear() => ItemsSource = null;

    /// <summary>当前已实例化的块数（测试/探针读数：虚拟化生效时应远小于总块数）。</summary>
    internal int RealizedCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < Items.Count; i++)
            {
                if (ItemContainerGenerator.ContainerFromIndex(i) is not null)
                {
                    count++;
                }
            }

            return count;
        }
    }

    protected override DependencyObject GetContainerForItemOverride()
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        text.SetResourceReference(TextBlock.FontSizeProperty, "Type.Content");
        text.SetResourceReference(TextBlock.LineHeightProperty, "Line.Content");
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        return text;
    }

    protected override bool IsItemItsOwnContainerOverride(object item) => item is TextBlock;

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is TextBlock text)
        {
            text.Text = item as string ?? string.Empty;
        }
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        base.ClearContainerForItemOverride(element, item);
        if (element is TextBlock text)
        {
            text.Text = string.Empty;
        }
    }
}
