using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 管理窗详情三态（票 24 / UI 报告 §6.4）：未选中 = 空态 + 键位提示；单选 =
/// 元信息头 → 正文（散文用比例字体，等宽只给代码、路径、颜色）→ 属性区
/// （标签 / 备注 / 归组，行尾键帽）；多选 = 批量面板（"已选 n 条" + 构成 +
/// 整理组 + AI 组，动作带条数）。Agent 结果也住这里——详情栏是"正在读"的
/// 地方。全屏预览（按住 Space）同属本文件。
/// </summary>
public partial class LibraryWindow
{
    /// <summary>详情体当前内容（避免无谓重建）。</summary>
    private object? _detailState;

    private void UpdateDetail()
    {
        if (_store is null)
        {
            return;
        }

        var selected = SelectedItems();

        // Agent 运行中：结果面板占住详情（用户此刻读的是它）。
        if (_agentRun is not null)
        {
            RefreshSuggestedTargets(selected);
            return;
        }

        var state = selected.Count switch
        {
            0 => "empty",
            1 => $"one:{selected[0].Id}",
            _ => $"many:{_settings().Backend.IsConfigured}:{_translateBatch is not null}:{selected.Count}:{string.Join(',', selected.Select(item => item.Id).OrderBy(id => id).Take(64))}",
        };
        if (state == (string?)_detailState)
        {
            return;
        }

        _detailState = state;
        DetailBody.Children.Clear();

        if (selected.Count == 0)
        {
            BuildDetailEmpty();
        }
        else if (selected.Count == 1)
        {
            BuildDetailSingle(selected[0]);
        }
        else
        {
            BuildDetailBatch(selected);
        }
    }

    /// <summary>空态（§6.4 详情）：说得出下一步，而不像加载失败。</summary>
    private void BuildDetailEmpty()
    {
        var empty = new EmptyState
        {
            Glyph = "\uE8B7",
            Title = "选择左侧的一条记录",
            Description = "↑↓ 移动 · Shift+↑↓ 连选 · Enter 复制 · Ctrl+F 搜索",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 48, 0, 48),
        };
        DetailBody.Children.Add(empty);
    }

    // --- 单选 -------------------------------------------------------------------

    private void BuildDetailSingle(EntryItem item)
    {
        var entry = _store.Get(item.Id);

        DetailBody.Children.Add(BuildDetailMetaHeader(item, entry));

        if (entry?.Expression is { } pair) BuildExpressionDetail(entry, pair);

        if (item.Thumbnail is not null)
        {
            var image = new Image
            {
                MaxHeight = 320,
                HorizontalAlignment = HorizontalAlignment.Left,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 12, 0, 0),
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            DetailBody.Children.Add(image);
            if (entry is not null)
            {
                FillDetailImage(entry, image, DetailBody.ActualWidth > 0 ? DetailBody.ActualWidth : 560, 320);
            }
        }

        // 正文：散文用比例字体（Type.Content），等宽只给代码、路径、颜色——
        // 评审 3.8 P1 点名的"中文散文用等宽"在此纠正。
        var mono = entry is null
            ? false
            : entry.Kind == EntryKind.Files
               || entry.Subtype is EntrySubtype.Link or EntrySubtype.LocalPath or EntrySubtype.Color;

        var body = new TextBox
        {
            IsReadOnly = true,
            IsReadOnlyCaretVisible = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            MinHeight = 96,
            Margin = new Thickness(0, 12, 0, 0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Text = entry is null ? item.Preview
                : entry.Kind == EntryKind.Files ? string.Join(Environment.NewLine, entry.Files)
                : entry.Text,
        };
        body.SetResourceReference(TextBox.FontSizeProperty, mono ? "Type.ContentMono" : "Type.Content");
        if (mono)
        {
            body.SetResourceReference(TextBox.FontFamilyProperty, "Font.Mono");
        }

        DetailBody.Children.Add(body);
        if (entry is { Kind: EntryKind.Text })
        {
            var edit = new Button
            {
                Content = "编辑与解释…",
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "打开选中文字或全文的副本，不修改历史条目",
            };
            edit.SetResourceReference(StyleProperty, "FlyoutButton");
            edit.Click += (_, _) =>
            {
                if (!edit.IsVisible || _logPageActive || Primary?.Id != entry.Id) return;
                App.EditResult(body.SelectionLength > 0 ? body.SelectedText : body.Text, entry.SourceApp, entry.Expression?.SourceApp);
            };
            DetailBody.Children.Add(edit);
        }

        BuildDetailAttributes(item, entry);
    }

    private void BuildExpressionDetail(Entry entry, ExpressionInfo pair)
    {
        var book = new ExpressionBook(_store, () => _settings().BuildExclusionPolicy(), TimeProvider.System);
        DetailBody.Children.Add(BuildDetailSectionLabel($"{ExpressionUi.Label(pair)} · 原文"));
        var original = new TextBox
        {
            Text = pair.Original, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 8), MaxHeight = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        original.SetResourceReference(FontSizeProperty, "Type.ContentCompact");
        System.Windows.Automation.AutomationProperties.SetName(original, "表达原文");
        DetailBody.Children.Add(original);
        bool Current() => original.IsVisible && !_logPageActive && Primary?.Id == entry.Id;
        var actions = new WrapPanel();
        actions.Children.Add(BuildBatchButton("复制原文", () =>
        {
            if (!Current()) return;
            if (!book.CanUse(entry))
            {
                ShowLightFeedback("表达已变化或命中排除规则，未复制。");
                return;
            }
            ShowLightFeedback(_clipboard?.SetText(pair.Original) == true ? "已复制原文" : "复制失败");
        }));
        actions.Children.Add(BuildBatchButton("编辑双语表达…", () =>
        {
            if (!Current()) return;
            var editor = new ExpressionEditorWindow(book, entry) { Owner = this };
            editor.ShowDialog();
            if (editor.Outcome is { } result) ShowLightFeedback(ExpressionUi.Feedback(result));
        }));
        DetailBody.Children.Add(actions);
        DetailBody.Children.Add(BuildDetailSectionLabel("译文"));
    }

    private FrameworkElement BuildDetailMetaHeader(EntryItem item, Entry? entry)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };

        var local = item.CreatedAt.ToLocalTime();
        var uses = entry?.UseCount ?? 0;
        var words = item.Kind == EntryKind.Image
            ? (entry?.ImageWidth > 0 ? $"{entry!.ImageWidth}×{entry.ImageHeight}" : "图片")
            : $"{item.Text.Length} 字";

        var meta = new TextBlock
        {
            Text = $"{local:yyyy-MM-dd HH:mm}  ·  {(string.IsNullOrEmpty(item.SourceApp) ? "未知来源" : item.SourceApp)}"
                + $"  ·  {words}  ·  使用 {uses} 次",
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = item.Text.Length > 0 ? item.Text[..Math.Min(200, item.Text.Length)] : null,
        };
        meta.SetResourceReference(TextBlock.FontSizeProperty, "Type.Caption");
        meta.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        header.Children.Add(meta);
        return header;
    }

    /// <summary>
    /// How many detail-picture requests have been made. Incremented per
    /// selection; a decode that comes back holding an older number describes
    /// an entry the user has already moved past.
    /// </summary>
    private int _detailImageRequests;

    /// <summary>
    /// The detail picture, decoded on the thread pool (O-36): a 4K original
    /// is megabytes of PNG, and the decode used to happen between the list's
    /// two paints. The counter keeps a fast walk down the list from landing
    /// one entry's picture on another's row.
    ///
    /// Shown and decoded the way the bar's preview is (用户实录 2026-10-09：
    /// 预览图片是低分辨率的): fitted into the box at one image pixel per screen
    /// pixel at most, decoded at the screen pixels it is shown with — a fixed
    /// 640 was blown up on any scaled screen and on any wide pane.
    /// </summary>
    private void FillDetailImage(Entry entry, Image target, double boxWidth, double boxHeight)
    {
        var request = ++_detailImageRequests;
        target.Source = null;

        // The box lands on whole screen pixels and the original decodes to
        // exactly them; a row without a stored size decodes by width alone.
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var decode = (Width: PreviewSizing.DecodeWidth(0, boxWidth, scale), Height: 0);
        if (entry.ImageWidth > 0 && entry.ImageHeight > 0)
        {
            var display = PreviewSizing.FitImage(entry.ImageWidth, entry.ImageHeight, boxWidth, boxHeight, scale);
            target.MaxWidth = display.Width;
            target.MaxHeight = display.Height;
            decode = PreviewSizing.DecodeSize(entry.ImageWidth, entry.ImageHeight, display, scale);
        }

        // The existence check moves into the background task (O-36): the
        // original can live on a slow or offline drive, and this method runs
        // on the UI thread as the selection changes. The verdict is recorded
        // in the shared cache for the next render.
        var originalPath = entry.OriginalPath;
        var thumbnail = entry.ThumbnailPng;
        var dispatcher = Dispatcher;
        var probe = _fileProbe;

        Task.Run(() =>
        {
            var source = originalPath is { Length: > 0 } path && OriginalPresent(path, probe)
                ? DecodeImageFile(path, decode.Width, decode.Height)
                : null;
            source ??= AppIconCache.Decode(thumbnail, 480);

            dispatcher.BeginInvoke(() =>
            {
                if (request != _detailImageRequests)
                {
                    return;
                }

                if (source is null)
                {
                    // expected: 原图损坏或已被清理——收起图片区，条目本身照常。
                    target.Visibility = Visibility.Collapsed;
                    return;
                }

                target.Source = source;
            });
        });
    }

    /// <summary>Reads the original's existence off the UI thread and teaches the shared cache.</summary>
    private static bool OriginalPresent(string path, FileExistenceCache probe)
    {
        var present = File.Exists(path);
        probe.Record(path, present, isDirectory: false);
        return present;
    }

    /// <summary>
    /// Decodes an image file off the calling thread; null when it cannot be read.
    /// A height of 0 keeps the picture's shape from the width.
    /// </summary>
    private static ImageSource? DecodeImageFile(string path, int pixelWidth, int pixelHeight)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = pixelWidth;
            if (pixelHeight > 0)
            {
                image.DecodePixelHeight = pixelHeight;
            }

            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception failure) when (
            failure is IOException or UnauthorizedAccessException
            or NotSupportedException or FileFormatException)
        {
            // expected: an unreadable or vanished original (deleted behind
            // the list, offline share) shows the entry without a preview.
            return null;
        }
    }

    /// <summary>属性区（§6.4 单选）：标签 / 备注 / 归组，行尾键帽（L0 教学）。</summary>
    private void BuildDetailAttributes(EntryItem item, Entry? entry)
    {
        var section = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        section.SetResourceReference(TextElement.FontSizeProperty, "Type.Body");

        // 标签行
        var tagsRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0), LastChildFill = false };
        AddPropertyLabel(tagsRow, "标签");

        var tagsHost = new WrapPanel();
        DockPanel.SetDock(tagsHost, Dock.Left);
        foreach (var tag in entry?.Tags ?? [])
        {
            tagsHost.Children.Add(BuildTagChip(tag));
        }

        var addTag = new Button
        {
            Content = "＋ 加标签",
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "加标签 · T",
        };
        addTag.SetResourceReference(StyleProperty, "FlyoutButton");
        addTag.Click += (_, _) => OpenTagMenu();
        tagsHost.Children.Add(addTag);
        tagsRow.Children.Add(tagsHost);
        AddRowKeyCap(tagsRow, "T");
        section.Children.Add(tagsRow);

        // 备注行
        var noteRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        AddPropertyLabel(noteRow, "备注");
        var note = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(entry?.Note) ? "未加备注" : entry!.Note,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 360,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (string.IsNullOrWhiteSpace(entry?.Note))
        {
            note.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
        }

        DockPanel.SetDock(note, Dock.Left);
        noteRow.Children.Add(note);

        var editNote = new Button
        {
            Content = string.IsNullOrWhiteSpace(entry?.Note) ? "添加" : "编辑",
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "备注 · N",
        };
        editNote.SetResourceReference(StyleProperty, "FlyoutButton");
        editNote.Click += (_, _) => EditNoteSelection();
        DockPanel.SetDock(editNote, Dock.Left);
        noteRow.Children.Add(editNote);
        AddRowKeyCap(noteRow, "N");
        section.Children.Add(noteRow);

        // 归组行
        var groupName = entry is null ? null : _store.GroupOf(entry)?.Name;
        var groupRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        AddPropertyLabel(groupRow, "归组");
        var group = new TextBlock
        {
            Text = groupName is { Length: > 0 } name ? name : "未分组",
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (groupName is not { Length: > 0 })
        {
            group.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
        }

        DockPanel.SetDock(group, Dock.Left);
        groupRow.Children.Add(group);

        var moveGroup = new Button
        {
            Content = groupName is { Length: > 0 } ? "改组" : "归组",
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(8, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = "归组 · G",
        };
        moveGroup.SetResourceReference(StyleProperty, "FlyoutButton");
        moveGroup.Click += (_, _) => OpenGroupMenu();
        DockPanel.SetDock(moveGroup, Dock.Left);
        groupRow.Children.Add(moveGroup);
        AddRowKeyCap(groupRow, "G");
        section.Children.Add(groupRow);

        DetailBody.Children.Add(section);
    }

    private static void AddPropertyLabel(DockPanel row, string label)
    {
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        text.SetResourceReference(TextBlock.FontSizeProperty, "Type.Caption");
        DockPanel.SetDock(text, Dock.Left);
        row.Children.Add(text);
        var gap = new Border { Width = 8 };
        DockPanel.SetDock(gap, Dock.Left);
        row.Children.Add(gap);
    }

    /// <summary>属性行尾的键帽（§5.2 L0：tooltip 和行内都教）。</summary>
    private static void AddRowKeyCap(DockPanel row, string key)
    {
        var cap = new ContentControl { Content = key, VerticalAlignment = VerticalAlignment.Center };
        cap.SetResourceReference(StyleProperty, "KeyCap");
        cap.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(cap, Dock.Right);
        row.Children.Add(cap);
    }

    private Button BuildTagChip(string tag)
    {
        var chip = new Button
        {
            Padding = new Thickness(8, 2, 6, 2),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand,
            ToolTip = "移除这个标签",
        };
        chip.SetResourceReference(StyleProperty, "FlyoutButton");
        chip.SetResourceReference(Control.BackgroundProperty, "Brush.SurfaceSubtle");
        // 复合内容派生不出名字；动作与 tooltip 同一句话（票 27 / U-29）。
        System.Windows.Automation.AutomationProperties.SetName(chip, $"移除标签 {tag}");
        chip.Click += (_, _) => RemoveTagFromSelection(tag);

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var text = new TextBlock { Text = "#" + tag, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.FontSizeProperty, "Type.Caption");
        var close = new TextBlock { Text = "\uE711", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        close.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icon");
        close.SetResourceReference(TextBlock.FontSizeProperty, "Size.IconXs");
        close.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        panel.Children.Add(text);
        panel.Children.Add(close);
        chip.Content = panel;
        return chip;
    }

    // --- 多选批量面板 -------------------------------------------------------------

    /// <summary>批量面板（§6.4 多选）："已选 n 条" + 构成 + 整理组 + AI 组，动作带条数。</summary>
    private void BuildDetailBatch(List<EntryItem> selected)
    {
        var texts = selected.Count(item => item.Kind == EntryKind.Text);
        var images = selected.Count(item => item.Kind == EntryKind.Image);
        var files = selected.Count(item => item.Kind == EntryKind.Files);

        var title = new TextBlock { Text = $"已选 {selected.Count} 条" };
        title.SetResourceReference(TextBlock.FontSizeProperty, "Type.Subtitle");
        title.SetResourceReference(TextElement.FontWeightProperty, "Weight.Emphasis");
        DetailBody.Children.Add(title);

        var mix = new TextBlock
        {
            Text = $"构成：文本 {texts} · 图片 {images} · 文件 {files}",
            Margin = new Thickness(0, 4, 0, 0),
        };
        mix.SetResourceReference(TextBlock.FontSizeProperty, "Type.Body");
        mix.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        DetailBody.Children.Add(mix);

        // 整理组（§6.4：多选时的整理动作）。
        DetailBody.Children.Add(BuildDetailSectionLabel("整理"));
        var organize = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };

        // 评审 2026-10-16 F-12：按选中先后、一条一行，贴回打开历史窗口前所在的窗口。
        organize.Children.Add(BuildBatchButton($"粘贴全部 {selected.Count} 条", PasteAll));
        var pin = MarkState.For(selected, item => item.IsPinned).ActionLabel("置顶");
        var favorite = MarkState.For(selected, item => item.Favorite).ActionLabel("收藏");
        organize.Children.Add(BuildBatchButton($"{pin} {selected.Count} 条", () => OnTogglePin(this, new RoutedEventArgs())));
        organize.Children.Add(BuildBatchButton($"{favorite} {selected.Count} 条", () => OnToggleFavorite(this, new RoutedEventArgs())));
        organize.Children.Add(BuildBatchButton("加标签…", OpenTagMenu));
        organize.Children.Add(BuildBatchButton("归组…", OpenGroupMenu));
        DetailBody.Children.Add(organize);

        // 只有确认栏知道实际参与条数，按钮不把未过滤的选中数当作请求数。
        DetailBody.Children.Add(BuildDetailSectionLabel("AI 处理"));
        var ai = new WrapPanel { Margin = new Thickness(0, 4, 0, 0), IsEnabled = _translateBatch is null };
        if (!_settings().Backend.IsConfigured)
        {
            ai.Children.Add(BuildBatchButton("配置自备模型…", () => OpenSettingsAt?.Invoke("service.backend-kind")));
            DetailBody.Children.Add(ai);
            return;
        }
        foreach (var (label, kind) in new[]
                 {
                     ("总结…", AgentActionKind.Summarise),
                     ("合并成笔记", AgentActionKind.MergeIntoNote),
                     ("改写", AgentActionKind.Rewrite),
                     ("建议标签", AgentActionKind.SuggestTags),
                 })
        {
            ai.Children.Add(BuildBatchButton(label, () => RunAgent(kind)));
        }

        ai.Children.Add(BuildBatchButton("批量翻译…", RunTranslateBatch));
        DetailBody.Children.Add(ai);
    }

    private FrameworkElement BuildDetailSectionLabel(string label)
    {
        var text = new TextBlock { Text = label, Margin = new Thickness(0, 16, 0, 0) };
        text.SetResourceReference(TextBlock.FontSizeProperty, "Type.Caption");
        text.SetResourceReference(TextElement.FontWeightProperty, "Weight.Emphasis");
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        return text;
    }

    private Button BuildBatchButton(string label, Action action)
    {
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = Cursors.Hand,
        };
        button.SetResourceReference(StyleProperty, "FlyoutButton");
        button.SetResourceReference(Control.BackgroundProperty, "Brush.SurfaceSubtle");
        button.Click += (_, _) => action();
        return button;
    }

    // --- 错误反馈（§6.4 反馈：错误用详情栏顶部的 InfoBar）---------------------------

    private void ShowError(string title, string message)
    {
        DetailNotice.Severity = InfoBarSeverity.Danger;
        DetailNotice.Title = title;
        DetailNotice.Message = message;
        DetailNotice.IsOpen = true;
    }

    // --- 全屏预览（§6.4：按住 Space；单栏窄窗下"看全文"的唯一途径）-------------------

    private bool _previewOpen;

    private void OpenPreview()
    {
        if (_previewOpen || Primary is not { } item)
        {
            return;
        }

        PreviewBody.Children.Clear();

        if (item.Thumbnail is not null && _store.Get(item.Id) is { } entry)
        {
            var image = new Image
            {
                MaxHeight = 520,
                HorizontalAlignment = HorizontalAlignment.Left,
                Stretch = Stretch.Uniform,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            PreviewBody.Children.Add(image);

            // 预览层还没摆过（Collapsed），宽度从内容区取：减去预览正文的左右边距 24 + 24。
            FillDetailImage(entry, image, Math.Max(200, HistoryContent.ActualWidth - 48), 520);
        }
        else if (item.Kind == EntryKind.Files && _store.Get(item.Id) is { } files)
        {
            var list = new TextBox
            {
                IsReadOnly = true,
                TextWrapping = TextWrapping.NoWrap,
                Text = string.Join(Environment.NewLine, files.Files),
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
            };
            list.SetResourceReference(TextBox.FontSizeProperty, "Type.ContentMono");
            list.SetResourceReference(TextBox.FontFamilyProperty, "Font.Mono");
            PreviewBody.Children.Add(list);
        }
        else
        {
            var text = new TextBlock
            {
                Text = item.Text,
                TextWrapping = TextWrapping.Wrap,
            };
            text.SetResourceReference(TextBlock.FontSizeProperty, "Type.Content");
            text.SetResourceReference(TextBlock.LineHeightProperty, "Line.Content");
            text.SetValue(TextBlock.LineStackingStrategyProperty, LineStackingStrategy.BlockLineHeight);
            PreviewBody.Children.Add(text);
        }

        PreviewHint.Text = "松开 Space 关闭 · Esc";
        PreviewLayer.Visibility = Visibility.Visible;
        _previewOpen = true;
    }

    private void ClosePreview()
    {
        if (!_previewOpen)
        {
            return;
        }

        PreviewLayer.Visibility = Visibility.Collapsed;
        _previewOpen = false;
        PreviewBody.Children.Clear();
    }

    // --- Agent 结果区（多选批量面板与「⋯ › AI 处理」的输出都住这里）------------------

    private AgentRun? _agentRun;
    private CancellationTokenSource? _agentCancellation;
    private TextBox? _agentOutputView;
    private TextBlock? _agentTitleView;
    private ItemsControl? _suggestedTagsView;

    /// <summary>「存为条目」（评审 2026-10-16 F-17）：结果完整到手才点得动；存一次就够。</summary>
    private Button? _agentSaveButton;
    private AgentActionKind _agentKind;
    private IReadOnlyList<Entry> _agentSources = [];
    private HashSet<long> _agentSelection = [];

    /// <summary>
    /// Agent 动作要的是通用对话模型，只有自备密钥供得起（ADR-0009/票 08）。
    /// 没配就收起入口并说明去哪——而不是点了才在结果框里报一次运行时失败。
    /// </summary>
    private void RefreshAgentActions()
    {
        SyncMoreMenuActions();
    }

    /// <summary>
    /// Runs an action over exactly what the user selected. Every path to a
    /// model request starts here: a selection the user made and a button the
    /// user pressed. There is no automatic, background or per-entry
    /// processing anywhere in Shiyu.
    /// </summary>
    private async void SendAgent(AgentActionKind kind, HistoryAiPlan plan, AppSettings settings)
    {
        if (_logPageActive || !IsVisible || _translateBatch is not null) return;
        using var cancellation = new CancellationTokenSource();
        AgentRun? run = null;
        // async void 逃出去的异常是进程级崩溃（O-05）：面板组装与运行途中
        // 的意外要么记进日志，要么变成详情栏 InfoBar 的一句人话，绝不带走
        // 常驻的记录工具。
        try
        {
            var sendable = plan.Sources;
            var skipped = plan.Skipped;
            run = new AgentRun(_model(settings));
            ReleaseAgent();
            _agentRun = run;
            _agentCancellation = cancellation;
            _agentKind = kind;
            _agentSources = sendable;
            _agentSelection = plan.SelectedIds.ToHashSet();
            var skippedHint = skipped > 0 ? $" · 已跳过 {skipped} 条" : string.Empty;
            var stop = ShowAgentView(run, $"{AgentActions.Label(kind)} · {sendable.Count} 条{skippedHint}", AgentActions.CanSaveResult(kind));
            _detailState = null;
            ApplyDetailLayout(ActualWidth >= DualPaneThreshold);
            run.Updated += () =>
            {
                if (!ReferenceEquals(_agentRun, run) || cancellation.IsCancellationRequested
                    || run.Output is not { Length: > 0 } output || _agentOutputView is not { } view
                    || output == view.Text) return;

                // Updating Text resets the caret. Keep a range selected
                // during generation when later chunks extend that answer.
                var start = view.SelectionStart;
                var selected = view.SelectedText;
                if (output.StartsWith(view.Text, StringComparison.Ordinal))
                    view.AppendText(output[view.Text.Length..]);
                else
                    view.Text = output;
                if (selected.Length > 0 && start <= view.Text.Length
                    && view.Text.AsSpan(start).StartsWith(selected, StringComparison.Ordinal))
                    view.Select(start, selected.Length);
            };

            // AgentRun 在调用线程的同步上下文交付片段。换任务先解除归属，再通知后端取消。
            await run.RunAsync(kind, sendable, cancellation.Token);
            if (!ReferenceEquals(_agentRun, run) || cancellation.IsCancellationRequested) return;
            stop.Visibility = Visibility.Collapsed;
            if (run.State == TranslationState.Failed || run.Output.Length == 0)
            {
                if (run.Output.Length > 0 && AgentActions.CanSaveResult(kind))
                {
                    if (_agentTitleView is { } title) title.Text += " · 未完成";
                    ShowError("生成中断", "已保留收到的文字，可复制或编辑，不能作为完整结果保存。");
                }
                else
                {
                    CloseAgentView();
                    ShowError("处理失败", run.Error ?? "模型服务没有给出结果。");
                }
                return;
            }

            if (run.State != TranslationState.Finished) return;
            if (_agentSaveButton is { } save) save.IsEnabled = true;
            if (kind == AgentActionKind.SuggestTags)
            {
                if (_suggestedTagsView is not null)
                {
                    _suggestedTagsView.ItemsSource = AgentActions.ParseSuggestedTags(run.Output);
                }

                RefreshSuggestedTargets(SelectedItems());
            }
        }
        catch (Exception failure)
        {
            // RunAsync 已把模型失败收敛成状态；这里是面板自身的意外。
            if (run is not null && !ReferenceEquals(_agentRun, run)) return;
            Log.Event(LogEvent.AgentActionFailed, failure);
            if (run is not null) CloseAgentView();
            ShowError("处理失败", "无法完成这次处理，请重新选择后再试。");
        }
        finally
        {
            if (ReferenceEquals(_agentCancellation, cancellation)) _agentCancellation = null;
        }
    }

    /// <summary>Agent 结果面板（§6.4 详情）：标题 + 流式输出 + 建议标签 + 复制 + 存为条目。</summary>
    private Button ShowAgentView(AgentRun run, string title, bool canSave)
    {
        bool Current() => ReferenceEquals(_agentRun, run);
        DetailNotice.IsOpen = false;
        DetailBody.Children.Clear();

        var head = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        var heading = new TextBlock { Text = title };
        heading.SetResourceReference(TextBlock.FontSizeProperty, "Type.Subtitle");
        heading.SetResourceReference(TextElement.FontWeightProperty, "Weight.Emphasis");
        DetailBody.Children.Add(heading);

        var copy = new Button
        {
            Content = "复制结果",
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
        };
        copy.SetResourceReference(StyleProperty, "FlyoutButton");
        copy.Click += (_, _) => { if (Current()) CopyAgentOutput(copy); };
        head.Children.Add(copy);

        _agentSaveButton = null;
        if (canSave)
        {
            var edit = new Button
            {
                Content = "编辑与解释…",
                ToolTip = "编辑结果或选择其中一段让模型解释",
            };
            edit.SetResourceReference(StyleProperty, "FlyoutButton");
            edit.Click += (_, _) =>
            {
                if (Current() && AgentOutputTarget() is { Length: > 0 } text)
                {
                    App.EditResult(text, _agentSources.SelectMany(row => new[] { row.SourceApp, row.Expression?.SourceApp })
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
                }
            };
            head.Children.Add(edit);

            var save = new Button
            {
                Content = "存为条目",
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                IsEnabled = false,
                ToolTip = "把结果存成一条新记录，备注里写明由哪几条生成",
            };
            ToolTipService.SetShowOnDisabled(save, true);
            save.SetResourceReference(StyleProperty, "FlyoutButton");
            save.Click += (_, _) => { if (Current() && save.IsEnabled) SaveAgentOutput(save); };
            head.Children.Add(save);
            _agentSaveButton = save;
        }

        var stop = new Button { Content = "停止生成", Margin = new Thickness(0, 0, 6, 0) };
        stop.SetResourceReference(StyleProperty, "FlyoutButton");
        stop.Click += (_, _) =>
        {
            if (!Current() || _agentCancellation is not { } active) return;
            stop.Visibility = Visibility.Collapsed;
            heading.Text = title + " · 已停止";
            if (run.Output.Length == 0 && _agentOutputView is not null) _agentOutputView.Text = "已停止，未收到正文。";
            active.Cancel();
        };
        head.Children.Add(stop);

        var close = new Button
        {
            Content = "关闭",
            Padding = new Thickness(12, 4, 12, 4),
            Cursor = Cursors.Hand,
        };
        close.SetResourceReference(StyleProperty, "FlyoutButton");
        close.Click += (_, _) => { if (Current()) CloseAgentView(); };
        head.Children.Add(close);
        DetailBody.Children.Add(head);

        _agentTitleView = heading;

        // AI 结果是被阅读的正文：Type.Content 18/31（ADR-0012 排版 2）。
        var output = new TextBox
        {
            Text = "正在处理…",
            TextWrapping = TextWrapping.Wrap,
            IsReadOnly = true,
            IsInactiveSelectionHighlightEnabled = true,
            IsUndoEnabled = false,
        };
        output.SetResourceReference(StyleProperty, "SelectableText");
        output.SetResourceReference(TextBox.FontSizeProperty, "Type.Content");
        output.SetResourceReference(TextBlock.LineHeightProperty, "Line.Content");
        output.SetValue(TextBlock.LineStackingStrategyProperty, LineStackingStrategy.BlockLineHeight);
        _agentOutputView = output;
        DetailBody.Children.Add(output);

        var tags = new ItemsControl { Margin = new Thickness(0, 12, 0, 0) };
        var panel = new System.Windows.FrameworkElementFactory(typeof(WrapPanel));
        tags.ItemsPanel = new ItemsPanelTemplate(panel);
        var template = new DataTemplate();
        var chipFactory = new System.Windows.FrameworkElementFactory(typeof(Button));
        chipFactory.SetBinding(Button.ContentProperty, new System.Windows.Data.Binding());
        chipFactory.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, _) =>
        {
            if (ReferenceEquals(_agentRun, run) && sender is Button { Content: string tag })
                OnAcceptSuggestedTag(tag);
        }));
        template.VisualTree = chipFactory;
        tags.ItemTemplate = template;
        _suggestedTagsView = tags;
        DetailBody.Children.Add(tags);
        return stop;
    }

    private void ReleaseAgent()
    {
        var active = _agentCancellation;
        _agentCancellation = null;
        _agentRun = null;
        _agentOutputView = null;
        _agentTitleView = null;
        _suggestedTagsView = null;
        _agentSaveButton = null;
        _agentSources = [];
        _agentSelection.Clear();
        _detailState = null;
        active?.Cancel();
    }

    private void CloseAgentView()
    {
        ReleaseAgent();
        ApplyDetailLayout(ActualWidth >= DualPaneThreshold);
    }

    private void RefreshSuggestedTargets(IReadOnlyList<EntryItem> selected)
    {
        if (_agentKind != AgentActionKind.SuggestTags || _agentRun?.State != TranslationState.Finished
            || _suggestedTagsView is null || _agentOutputView is null) return;

        var same = _agentSelection.SetEquals(selected.Select(item => item.Id));
        _suggestedTagsView.IsEnabled = same;
        _agentOutputView.Text = !same
            ? "选择已变化，建议已停用。请重新选中原来的条目，或重新生成。"
            : _suggestedTagsView.Items.Count == 0 ? "本次没有可用的标签建议。"
            : $"点击标签，添加到本次参与处理的 {_agentSources.Count} 条记录：";
    }

    private void OnAcceptSuggestedTag(string tag)
    {
        // 即使 Click 在换行之前已排队，也不能把旧建议写到新选择，或写到未发送的条目。
        if (_agentKind != AgentActionKind.SuggestTags || _agentRun?.State != TranslationState.Finished
            || !_agentSelection.SetEquals(SelectedItems().Select(item => item.Id))) return;

        try
        {
            int? added = null;
            SelfWrite(() => added = _store.TryApplySuggestedTag(_agentSources, tag));
            ReloadPreservingSelection();
            ShowLightFeedback(added switch
            {
                null => "原条目已变化，未添加标签。请重新生成。",
                0 => "这些条目已有这个标签。",
                _ => $"已把「{tag}」加到 {added} 条",
            });
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.AgentActionFailed, failure, ("tag", 1));
            ShowError("添加标签失败", "请刷新列表后重试。");
        }
    }

    private string? AgentOutputTarget()
    {
        if (_agentRun?.Output is not { Length: > 0 } answer) return null;
        return _agentKind != AgentActionKind.SuggestTags && _agentOutputView is { SelectionLength: > 0 } output
            ? output.SelectedText : answer;
    }

    private void CopyAgentOutput(Button source)
    {
        if (AgentOutputTarget() is { Length: > 0 } output)
        {
            source.Content = _clipboard?.SetText(output) == true ? "已复制" : "复制失败";
        }
    }

    /// <summary>
    /// 结果存成一条新记录（评审 2026-10-16 F-17），备注写明来源；存过就不再存第二份。
    /// </summary>
    private void SaveAgentOutput(Button source)
    {
        if (_agentRun is not { State: TranslationState.Finished, Output: { Length: > 0 } output }
            || _pipeline is not { } pipeline)
        {
            return;
        }

        try
        {
            Entry? saved = null;
            SelfWrite(() => saved = pipeline.RecordActionResult(output, _agentKind, _agentSources));
            if (saved is null)
            {
                ShowLightFeedback("来源已变化或命中排除规则，未保存。");
                return;
            }

            source.Content = "已存为条目";
            source.IsEnabled = false;
            Reload();
            ShowLightFeedback("已存为一条新记录，备注里写着来源。");
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.AgentActionFailed, failure, ("save", 1));
            ShowError("没能存为条目", "可以先「复制结果」，再试一次。");
        }
    }

    // --- 批量翻译（「⋯ › AI 处理」与批量面板共用）--------------------------------------

    private CancellationTokenSource? _translateBatch;

    private void OnCancelTranslationBatch(object sender, RoutedEventArgs e)
    {
        if (_translateBatch is not { IsCancellationRequested: false } batch) return;
        CancelTranslationBatch.IsEnabled = false;
        CancelTranslationBatch.Content = "正在停止…";
        batch.Cancel();
    }

    /// <summary>
    /// Translates the selection one entry at a time and files each result as
    /// a linked translation. Only what is selected is ever sent; cancelling
    /// keeps everything already filed — a half-done batch is still half done.
    /// </summary>
    private async void SendTranslationBatch(HistoryAiPlan plan, AppSettings settings)
    {
        if (_translateBatch is not null || _logPageActive || !IsVisible || _pipeline is null)
        {
            return;
        }

        var selected = plan.Sources;
        var retryDepth = _browser.Loaded.Count + selected.Count;
        var filter = _browser.Filter;
        if (_agentRun is not null) CloseAgentView();
        using var cancellation = _translateBatch = new CancellationTokenSource();
        SetActionsBusy(true);

        var progress = new Progress<(int Done, int Total)>(step =>
        {
            if (ReferenceEquals(_translateBatch, cancellation) && !cancellation.IsCancellationRequested)
                CancelTranslationBatch.Content = $"停止批量翻译 · {step.Done}/{step.Total}";
        });

        TranslationBatch? batch = null;
        try
        {
            batch = new TranslationBatch(
                _store, _pipeline, settings.BuildExclusionPolicy(), _model(settings),
                settings.TargetLanguage, settings.SourceLanguage);
            var result = await batch.RunReviewedAsync(plan, _settings, progress, cancellation.Token);
            if (!IsVisible || _logPageActive) return;

            var skipped = plan.Skipped + result.Skipped;
            var report = cancellation.IsCancellationRequested
                ? $"已取消：成功 {result.Translated} 条，已完成部分已保留。"
                : "批量翻译完成：成功 " + result.Translated + " 条"
                  + (skipped > 0 ? $"，跳过 {skipped} 条" : string.Empty)
                  + (result.Failed > 0
                      ? $"，失败 {result.Failed} 条（{result.FailureReason ?? "原因未知"}）"
                      : string.Empty)
                  + "。";
            ReloadPreservingSelection();
            ShowLightFeedback(report);
            if (!cancellation.IsCancellationRequested) OfferBatchRetry(plan, batch, report, filter, retryDepth);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (IsVisible && !_logPageActive) ShowLightFeedback("批量翻译已取消，已完成部分已保留。");
        }
        catch (OperationCanceledException timeout)
        {
            Log.Event(LogEvent.BatchTranslationFailed, timeout, ("selected", selected.Count));
            if (IsVisible && !_logPageActive)
            {
                ReloadPreservingSelection();
                const string report = "批量翻译请求超时，已完成部分已保留，未开始的条目未发送。";
                ShowLightFeedback(report);
                if (batch is not null) OfferBatchRetry(plan, batch, report, filter, retryDepth);
            }
        }
        catch (Exception failure)
        {
            // A dead backend must cost nothing but this one sentence —
            // 以及一行日志（O-24）：批量失败的实际原因只在日志里看得全。
            Log.Event(LogEvent.BatchTranslationFailed, failure, ("selected", selected.Count));
            if (IsVisible && !_logPageActive) ShowError("翻译服务不可用", failure.Message);
        }
        finally
        {
            _translateBatch = null;
            SetActionsBusy(false);
        }
    }

    /// <summary>
    /// 批量翻译跑动时，会与它赛跑同一些行的写按钮先让路（票 32）；
    /// 翻译本身不可取消地占住的是「开始第二批」。
    /// </summary>
    private void SetActionsBusy(bool busy)
    {
        CancelTranslationBatch.Content = "停止批量翻译";
        CancelTranslationBatch.IsEnabled = busy;
        CancelTranslationBatch.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.IsEnabled = !busy;
        CopyButton.IsEnabled = !busy;
        PinButton.IsEnabled = !busy;
        FavoriteButton.IsEnabled = !busy;
        SyncMoreMenuActions();
        if (IsVisible && EntryList.SelectedItems.Count > 1) UpdateDetail();
    }
}
