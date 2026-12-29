using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// The library: the place for the weekly sort-through, as opposed to the quick
/// bar's dozens-of-times-a-day paste. It may be large and may linger.
///
/// 票 24 重设计（UI 报告 §6.4）：系统窗框 + Mica；头部 48 的 SearchBox 吃下
/// 全部筛选（token 化）；命令栏 40 取代底部按钮墙（危险操作收进「⋯」走
/// ContentDialog）；列表带日期分组头（今天/昨天/本周/更早，吸顶）；详情
/// 三态；撤销条浮在列表左下取代 StatusLabel。键盘模型见 <see cref="LibraryKeys"/>
/// （§5.2），详情三态与 Agent 结果区见 <see cref="LibraryDetail"/>，撤销/轻
/// 反馈见 <see cref="LibraryToast"/>，弹层与菜单见 <see cref="LibraryMenus"/>。
/// </summary>
public partial class LibraryWindow : Window
{
    /// <summary>
    /// Long enough that typing a word is one search rather than six, short
    /// enough that the list feels like it is keeping up.
    /// </summary>
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(180);

    /// <summary>§6.4 窗口：宽度 ≥ 960 双栏，更窄单栏（Space 全屏预览兜底）。</summary>
    private const double DualPaneThreshold = 960;

    /// <summary>§6.4 列表：双栏时列表列 400，详情拿走其余。</summary>
    private const double ListColumnWidth = 400;

    private readonly EntryStore _store;
    private readonly IHistoryClipboard? _clipboard;
    private readonly ImageArchive _images;
    private readonly Func<AppSettings, IStreamingModel> _model;
    private readonly HistoryBrowser _browser;
    private readonly ObservableCollection<EntryItem> _items = [];
    private readonly AppIconCache _icons;
    private readonly DispatcherTimer _searchDebounce;

    private readonly Func<AppSettings> _settings;
    private readonly ClipboardPipeline? _pipeline;

    // --- 筛选状态（token 的数据面）---------------------------------------------
    // 每项筛选各占一枚 token，Esc 按加入顺序从最新的弹起（§5.2）。
    // 自建分组按 id 筛选；EntryItem.GroupKey 只管列表的置顶 / 日期分段。
    private int _kindIndex;
    private int _subtypeIndex;
    private DateChoice _dateChoice = DateChoice.None;
    private string? _tag;
    private bool _favoriteOnly;
    private EntryGroup? _groupFilter;
    private readonly List<string> _tokenOrder = [];

    private readonly StoreRefresh _storeRefresh;

    /// <summary>
    /// 多选的先后（评审 2026-10-16 F-12「粘贴全部」按选中顺序）。重建列表、补回选中的那几拍里
    /// <see cref="_holdSelectionOrder"/> 拦着不记——那是程序在按列表顺序重放，不是用户在点。
    /// </summary>
    private readonly SelectionOrder _selectionOrder = new();
    private bool _holdSelectionOrder;

    private enum DateChoice { None, Today, Days7, Days30, Custom }

    /// <summary>
    /// 打开历史窗口之前用户所在的窗口（评审 2026-10-16 F-12）：「粘贴全部」贴回那里。每次呼出都由
    /// <see cref="LibraryModule"/> 重记；拾语自己的窗口不算。
    /// </summary>
    public IPasteTarget PasteTarget { get; set; } = default(ForegroundWindow);

    /// <summary>写剪贴板 + Ctrl+V 的那条路，与窄条同一个。探针实例没有，「粘贴全部」就只复制。</summary>
    public SelectionCapture? Paster { get; init; }

    public LibraryWindow(
        EntryStore store,
        IHistoryClipboard? clipboard,
        ImageArchive images,
        Func<AppSettings, IStreamingModel> model,
        AppIconCache icons,
        Func<AppSettings>? settings = null,
        ClipboardPipeline? pipeline = null)
    {
        InitializeComponent();

        _store = store;
        _clipboard = clipboard;
        _images = images;
        _model = model;
        _browser = new HistoryBrowser(store);
        _icons = icons;
        _settings = settings ?? (() => new AppSettings());
        _pipeline = pipeline;

        // 票 19 spike 配方（ADR-0012 §7，与票 23 设置窗同款）：非分层窗口透出
        // DWM 材质的前提是重定向面底色透明。材质没被系统接受时（旧系统），
        // 回退成不透明底色一档。
        SourceInitialized += (_, _) =>
        {
            if (System.Windows.PresentationSource.FromVisual(this)
                is System.Windows.Interop.HwndSource { CompositionTarget: { } target })
            {
                target.BackgroundColor = Colors.Transparent;
            }
        };
        Backdrop.Attach(this, () => BackdropKind.Mica, applied =>
        {
            if (!applied)
            {
                RootGrid.SetResourceReference(BackgroundProperty, "Brush.Background");
            }
        });

        _searchDebounce = new DispatcherTimer { Interval = SearchDelay };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            ApplyFilter();
        };

        _storeRefresh = new StoreRefresh(store, Dispatcher, selfWrite =>
        {
            if (!selfWrite) ReloadPreservingSelection();
        });

        // An undo left open when the window goes away must not leak the
        // kept-back original files: the expiry commits them.
        Closed += (_, _) =>
        {
            _storeRefresh.End();
            ClearAiReview();
            ReleaseAgent();
            _translateBatch?.Cancel();
            _searchDebounce.Stop();
            _logSearchDebounce?.Stop();
            CommitUndoExpiry();
        };

        // 别处的写入（窄条粘贴/置顶、导入、留存清扫）即时反映到本窗；自己的
        // 写入路径已经刷新过视觉，跳过（票 12）。
        _storeRefresh.Begin();

        SetupList();
        BuildFilterFlyout();
        BuildMoreMenu();

        // 留出两侧内边距、搜索图标和输入区；窄窗里多枚 token 横向滚动。
        SearchPill.SizeChanged += (_, e) => TokenScroller.MaxWidth = Math.Max(0, e.NewSize.Width - 144);
        SearchBox.GotKeyboardFocus += (_, _) => SearchPill.SetResourceReference(
            Border.BorderBrushProperty, "Brush.Accent");
        SearchBox.LostKeyboardFocus += (_, _) => SearchPill.SetResourceReference(
            Border.BorderBrushProperty, "Brush.StrokeStrong");

        // 票 27 / U-29：图标钮与复合内容钮的自动化名。命令栏的名字从 KeyMap
        // 取（名称单源）——按住 Ctrl 原位换键帽时可见文字消失，这个名字是
        // 键帽教学期间屏幕阅读器唯一的真相；「筛选」「更多操作」没有 KeyMap
        // 行（复合内容 UIA 派生不出名字），就地一句。
        AutomationProperties.SetName(SearchBox, "搜索历史");
        AutomationProperties.SetName(FilterButton, "筛选");
        AutomationProperties.SetName(CopyButton, KeyMap.AutomationName("copy", KeySurface.Library));
        SyncCommandBarToSelection();
        AutomationProperties.SetName(TagButton, KeyMap.AutomationName("tag", KeySurface.Library));
        AutomationProperties.SetName(DeleteButton, KeyMap.AutomationName("delete", KeySurface.Library));
        AutomationProperties.SetName(MoreButton, "更多操作");
        AutomationProperties.SetName(LogSearchBox, "搜索翻译记录");
        AutomationProperties.SetName(LogCopyButton, "复制译文");
        AutomationProperties.SetName(LogCopyOriginalButton, "复制原文");
        AutomationProperties.SetName(LogDeleteButton, "删除选中的翻译记录");
        AutomationProperties.SetName(LogEditButton, "编辑与解释译文");
        AutomationProperties.SetName(LogClearButton, "清空普通翻译记录，保留生词");
        // 轻反馈/撤销条是动态文本（LibraryToast）：Polite 活区，说了不打断。
        AutomationProperties.SetLiveSetting(ToastText, AutomationLiveSetting.Polite);

        EntryList.ListScrolled += OnListScrolled;
        EntryList.ItemsSource = _items;
        CommandManager.AddPreviewExecutedHandler(LogList, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Copy || e.OriginalSource is not MarkdownBox box) return;
            // 译文选区只走自己的纯文本写入口，不把 RichTextBox 的格式再记进历史。
            e.Handled = true;
            if (_logPageActive && ReferenceEquals(box.DataContext, _expandedLog) && !box.Selection.IsEmpty)
                CopyLog(translated: true);
        });

        ApplyDetailLayout(ActualWidth >= DualPaneThreshold);
        RefreshAgentActions();
        Reload();
        Loaded += (_, _) => EntryList.Focus();
    }

    /// <summary>
    /// 列表视图：置顶→正文完全匹配（搜索时）→今天→昨天→本周→更早。
    /// 分组头是不可选的 GroupItem，↑↓ / Ctrl+A 天然越过。
    /// </summary>
    private void SetupList()
    {
        var view = (ListCollectionView)CollectionViewSource.GetDefaultView(_items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EntryItem.GroupKey)));
        view.CustomSort = EntryRowOrder.Instance;

        var template = new DataTemplate();
        var factory = new System.Windows.FrameworkElementFactory(typeof(GroupHeaderView));
        template.VisualTree = factory;
        EntryList.GroupStyle.Add(new GroupStyle { HeaderTemplate = template });
    }

    private void SelfWrite(Action write) => _storeRefresh.SelfWrite(write);

    /// <summary>
    /// Activated 时刷新一次 Agent 动作可用性：设置可能在窗外被改好
    /// （引导完成、导入备份），回到本窗就该跟着亮起来。
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        RefreshAgentActions();
    }

    /// <summary>Reads the first page again, e.g. after the history changed underneath.</summary>
    public void Reload()
    {
        if (_groupFilter is { } selected)
        {
            // 分组可在别的窗口改名、隐藏或删除。只撤失效的组，不能把仍存在的空组也撤掉。
            var current = _store.Groups().FirstOrDefault(group => group.Id == selected.Id && !group.Hidden);
            if (current is null)
            {
                ResetToken("group"); // 改变 HistoryBrowser.Filter 已经会重读第一页。
                return;
            }

            if (current != selected)
            {
                _groupFilter = current;
                RefreshTokens();
            }
        }

        _browser.Reset();
        Rebuild();
    }

    /// <summary>窗口被再次呼出：两页都可能在它藏着时变过，当前页那一本重读。</summary>
    public void ReloadOnReturn()
    {
        Reload();
        if (_logPageActive)
        {
            ReloadLog();
        }
    }

    /// <summary>
    /// 「来源图标」改了（用户需求 2026-10-14）：按新设置重建各行，已经载入的页与选中都不动，
    /// 图标那一格当场收起或回来。
    /// </summary>
    public void ApplySourceIcons()
    {
        var chosen = EntryList.SelectedItems.OfType<EntryItem>().Select(item => item.Id).ToHashSet();
        _holdSelectionOrder = true;
        try
        {
            Rebuild();
            foreach (var item in _items.Where(item => chosen.Contains(item.Id)))
            {
                EntryList.SelectedItems.Add(item);
            }
        }
        finally
        {
            _holdSelectionOrder = false;
        }
    }

    private void ReloadPreservingSelection()
    {
        var chosen = EntryList.SelectedItems.OfType<EntryItem>().Select(item => item.Id).ToHashSet();
        _holdSelectionOrder = true;
        try
        {
            Reload();
            foreach (var item in _items.Where(item => chosen.Contains(item.Id)))
            {
                EntryList.SelectedItems.Add(item);
            }
        }
        finally
        {
            _holdSelectionOrder = false;
        }

        RefreshTagChoices();
    }

    private void Rebuild()
    {
        _listDrag.Release();
        _items.Clear();
        Append(_browser.Loaded);
        UpdateChrome();
        UpdateSticky();
    }

    private void Append(IEnumerable<Entry> entries)
    {
        var batch = entries.ToList();

        // One payload read per page, for the image rows alone — list rows are
        // narrow by design and the thumbnail is the only payload a row shows
        // (O-22).
        var blobs = _store.BlobsOf(
            [.. batch.Where(entry => entry.Kind == EntryKind.Image).Select(entry => entry.Id)]);

        // 「来源图标」（用户需求 2026-10-14）每页现读：设置改了，下一次重载就照新的来。
        var showIcons = _settings().ShowSourceIcons;
        var query = HistoryQuery.Parse(_browser.Query);
        foreach (var entry in batch)
        {
            _items.Add(EntryItem.From(entry, blobs.GetValueOrDefault(entry.Id), _icons.For, showIcons, query));
        }
    }

    internal void FollowRecording(RecordingDisplay recording)
        => recording.Bind(this, RecordingNotice, () =>
        {
            if (_listEmpty?.Visibility == Visibility.Visible) UpdateChrome();
        });

    private void UpdateChrome()
    {
        // "筛选数 / 总数"（§6.4 头部）：与窄条同口径——筛完不变的那个
        // "共 N 条"是评审点名的谎话。
        var total = _store.Count();
        CountLabel.Text = $"{_store.CountMatching(_browser.Filter)} / {total}";

        ShowListEmptyState(_items.Count == 0
            ? EmptyStates.For(_browser.Filter, _groupFilter?.Name, total,
                recordingPaused: RecordingNotice.Visibility == Visibility.Visible)
            : null);
    }

    // --- 空态（列表侧；详情侧的空态见 LibraryDetail）------------------------------

    private EmptyState? _listEmpty;

    private void ShowListEmptyState(EmptyStateCopy? copy)
    {
        if (copy is null)
        {
            if (_listEmpty is not null)
            {
                _listEmpty.Visibility = Visibility.Collapsed;
            }

            return;
        }

        if (_listEmpty is null)
        {
            _listEmpty = new EmptyState
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(24, 0, 24, 0),
            };
            (EntryList.Parent as Panel)?.Children.Add(_listEmpty);
        }

        _listEmpty.Title = copy.Headline;
        _listEmpty.Description = copy.Hint;
        _listEmpty.Content = copy.OfferClear ? BuildClearFiltersButton() : null;
        _listEmpty.Visibility = Visibility.Visible;
    }

    private Button BuildClearFiltersButton()
    {
        var clear = new Button { Content = "清除筛选", Padding = new Thickness(16, 5, 16, 5), Cursor = Cursors.Hand };
        clear.Click += (_, _) => ClearAllFilters();
        return clear;
    }

    // --- 筛选（数据面 → token 视觉 → HistoryFilter）--------------------------------

    private HistoryFilter ComposeFilter()
    {
        var now = DateTimeOffset.Now;
        var (customStart, customEnd) = _dateChoice == DateChoice.Custom
            ? RangeFromPickers(_customFromPick, _customToPick)
            : default;
        DateTimeOffset? from = _dateChoice switch
        {
            DateChoice.Today => new DateTimeOffset(now.Date, now.Offset),
            DateChoice.Days7 => now.AddDays(-7),
            DateChoice.Days30 => now.AddDays(-30),
            DateChoice.Custom => customStart,
            _ => null,
        };

        return new HistoryFilter
        {
            Query = SearchBox.Text,
            Tag = _tag,
            Favorite = _favoriteOnly ? true : null,
            Group = _groupFilter?.Id,
            Expressions = ExpressionUi.Filter(_subtypeIndex),
            Kind = _kindIndex switch
            {
                1 => EntryKind.Text,
                2 => EntryKind.Image,
                3 => EntryKind.Files,
                _ => null,
            },
            Subtype = _subtypeIndex switch
            {
                1 => EntrySubtype.Link,
                2 => EntrySubtype.Email,
                3 => EntrySubtype.Color,
                4 => EntrySubtype.LocalPath,
                _ => null,
            },
            From = from,
            To = customEnd,
        };
    }

    private void ApplyFilter()
    {
        _searchDebounce.Stop();
        _browser.Filter = ComposeFilter();
        Rebuild();
    }

    private void ClearAllFilters()
    {
        SearchBox.Text = string.Empty;
        _kindIndex = 0;
        _subtypeIndex = 0;
        ResetDateChoice();
        _tag = null;
        _favoriteOnly = false;
        _groupFilter = null;
        _tokenOrder.Clear();
        ApplyTokenChanges();
    }

    private void ApplyTokenChanges()
    {
        RefreshTokens();
        SyncFilterFlyout();
        ApplyFilter();
    }

    /// <summary>token 的加入顺序归一入口：Esc 从这里弹最新的（§5.2 逐层）。</summary>
    private void UpdateToken(string key, bool active)
    {
        _tokenOrder.Remove(key);
        if (active)
        {
            _tokenOrder.Add(key);
        }

        ApplyTokenChanges();
    }

    /// <summary>把某一组筛选归零（token 弹出、芯片点击共用）。</summary>
    private void ResetToken(string key)
    {
        switch (key)
        {
            case "kind": _kindIndex = 0; break;
            case "subtype": _subtypeIndex = 0; break;
            case "date": ResetDateChoice(); break;
            case "tag": _tag = null; break;
            case "favorite": _favoriteOnly = false; break;
            case "group": _groupFilter = null; break;
        }

        UpdateToken(key, active: false);
    }

    /// <summary>Esc 的"弹掉最新一枚 token"。</summary>
    private void PopNewestToken()
    {
        if (_tokenOrder.Count == 0)
        {
            return;
        }

        ResetToken(_tokenOrder[^1]);
    }

    /// <summary>token 芯片视觉（§6.4 头部）：一枚 token = 一个生效的筛选。</summary>
    private void RefreshTokens()
    {
        TokenHost.Children.Clear();

        foreach (var (key, label) in ActiveTokens())
        {
            var tokenKey = key;
            var chip = new Button
            {
                Height = 22,
                MinHeight = 0,
                Padding = new Thickness(8, 0, 6, 0),
                Margin = new Thickness(0, 0, 6, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"点击移除筛选「{label}」",
            };
            chip.SetResourceReference(StyleProperty, "FlyoutButton");
            chip.SetResourceReference(Control.BackgroundProperty, "Brush.AccentSubtle");
            AutomationProperties.SetName(chip, $"移除筛选「{label}」");
            chip.Click += (_, _) => ResetToken(tokenKey);

            var text = new TextBlock
            {
                Text = label, VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis,
            };
            text.SetResourceReference(TextBlock.FontSizeProperty, "Type.Caption");
            var close = new TextBlock { Text = "\uE711", Margin = new Thickness(6, 0, 0, 0) };
            close.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Icon");
            close.SetResourceReference(TextBlock.FontSizeProperty, "Size.IconXs");
            close.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
            close.VerticalAlignment = VerticalAlignment.Center;

            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(text);
            panel.Children.Add(close);
            chip.Content = panel;
            TokenHost.Children.Add(chip);
        }

        TokenScroller.ScrollToRightEnd();
    }

    private IEnumerable<(string Key, string Label)> ActiveTokens()
    {
        foreach (var key in _tokenOrder)
        {
            var label = key switch
            {
                "kind" => _kindIndex switch
                {
                    1 => "类型：文本",
                    2 => "类型：图片",
                    3 => "类型：文件",
                    _ => null,
                },
                "subtype" => _subtypeIndex switch
                {
                    1 => "链接",
                    2 => "邮箱",
                    3 => "颜色",
                    4 => "路径",
                    5 => "双语表达",
                    6 => "术语",
                    _ => null,
                },
                "date" => _dateChoice switch
                {
                    DateChoice.Today => "今天",
                    DateChoice.Days7 => "近 7 天",
                    DateChoice.Days30 => "近 30 天",
                    DateChoice.Custom when RangeFromPickers(_customFromPick, _customToPick) is ({ } f, { } t) =>
                        $"{f:M\\/d} ~ {t:M\\/d}",
                    _ => null,
                },
                "tag" => _tag is null ? null : $"#{_tag}",
                "favorite" => _favoriteOnly ? "只看收藏" : null,
                "group" => _groupFilter is null ? null : $"分组：{_groupFilter.Name}",
                _ => null,
            };

            if (label is not null)
            {
                yield return (key, label);
            }
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        // Restarted on every keystroke, so only the pause at the end searches.
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    /// <summary>搜索框的键盘细节：空文本上的 Backspace 弹掉最后一枚 token（§6.4）。</summary>
    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Back && SearchBox.Text.Length == 0 && _tokenOrder.Count > 0)
        {
            e.Handled = true;
            PopNewestToken();
        }
    }

    // --- 布局 -----------------------------------------------------------------------

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyDetailLayout(e.NewSize.Width >= DualPaneThreshold);

    /// <summary>
    /// ≥960 时列表 400 + 详情。窄窗平时单栏，但从更多菜单发起 AI 后
    /// 必须能看到结果和停止按钮，保留较窄的列表用于核对来源。
    /// </summary>
    private void ApplyDetailLayout(bool wide)
    {
        var showDetail = wide || _agentRun is not null || (EntryList.SelectedItems.Count == 1 && Primary?.Expression is not null);
        ListColumn.Width = showDetail ? new GridLength(wide ? ListColumnWidth : 260) : new GridLength(1, GridUnitType.Star);
        DetailColumn.Width = showDetail ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        DetailPane.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;
        UpdateDetail();
    }

    // --- 选择 -----------------------------------------------------------------------

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // A queued confirmation must never follow the next highlighted row.
        if (!_holdSelectionOrder) ClearAiReview();
        if (!_movingSelection)
        {
            _anchor = _lead = EntryList.SelectedIndex;
        }

        if (!_holdSelectionOrder)
        {
            _selectionOrder.Remove(e.RemovedItems.OfType<EntryItem>().Select(item => item.Id));
            _selectionOrder.Add(e.AddedItems.OfType<EntryItem>().Select(item => item.Id));
        }

        SyncCommandBarToSelection();
        SyncRowChecks();
        if (ActualWidth < DualPaneThreshold) ApplyDetailLayout(false);
        else UpdateDetail();
        UpdateSticky();
    }

    /// <summary>命令栏对齐真实状态：置顶钮说真话，收藏星空心/实心（§6 北极星 3）。</summary>
    private void SyncCommandBarToSelection()
    {
        var selected = EntryList.SelectedItems.OfType<EntryItem>();
        var pin = MarkState.For(selected, item => item.IsPinned);
        var favorite = MarkState.For(selected, item => item.Favorite);
        pin.Describe(PinButton, PinLabel, "pin");
        favorite.Describe(FavoriteButton, FavoriteLabel, "favorite");
        PinGlyphIcon.Text = pin.All ? "\uE77A" : "\uE718";
        FavoriteGlyph.Text = favorite.All ? "\uE735" : "\uE734";
    }

    // 命令栏、详情和快捷键必须描述并执行同一件事。混选只能补齐，
    // 不能因为第一行恰好有标记就取消其余条目的保护。
    private readonly record struct MarkState(bool HasMarked, bool HasUnmarked)
    {
        internal bool All => HasMarked && !HasUnmarked;

        internal static MarkState For(IEnumerable<EntryItem> items, Func<EntryItem, bool> marked)
        {
            bool yes = false, no = false;
            foreach (var item in items)
            {
                if (marked(item)) yes = true;
                else no = true;
                if (yes && no) break;
            }
            return new MarkState(yes, no);
        }

        internal string ActionLabel(string name) => All ? "取消" + name : name;

        internal void Describe(Button button, TextBlock label, string id)
        {
            var name = KeyMap.Find(id)!.Name;
            label.Text = ActionLabel(name);
            AutomationProperties.SetName(button, ActionLabel(KeyMap.AutomationName(id, KeySurface.Library)));
            AutomationProperties.SetItemStatus(button, (HasMarked, HasUnmarked) switch
            {
                (true, false) => "已" + name,
                (true, true) => "部分已" + name,
                (false, true) => "未" + name,
                _ => "未选择条目",
            });
        }
    }

    /// <summary>多选时每行出现复选框（§6.4）：已实现的行立即生效，之后的行在容器准备时跟上。</summary>
    private void SyncRowChecks()
    {
        var multi = EntryList.SelectedItems.Count >= 2;
        EntryList.MultiCheckMode = multi;
        foreach (var item in EntryList.Items)
        {
            if (EntryList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row)
            {
                RowProps.SetShowCheck(row, multi);
            }
        }
    }

    /// <summary>当前的主选条目（命令栏与详情都作用于它）。</summary>
    private EntryItem? Primary => EntryList.SelectedItem as EntryItem;

    private List<EntryItem> SelectedItems() => [.. EntryList.SelectedItems.OfType<EntryItem>()];

    /// <summary>
    /// 导出（评审 2026-10-16 F-19）：选中的按列表顺序（置顶在前、新的在前），全部就是整个历史；
    /// 条目在后台一条条读，全选上万条也不卡界面。
    /// </summary>
    private void ExportHistory()
    {
        var order = _items.Select((item, index) => (item.Id, index)).ToDictionary(pair => pair.Id, pair => pair.index);
        var ids = SelectedItems()
            .Select(item => item.Id)
            .OrderBy(id => order.GetValueOrDefault(id, int.MaxValue))
            .ToList();
        ExportUi.Run(
            this,
            "剪贴板历史",
            ids.Count,
            () => ids.Select(id => _store.Get(id)).OfType<Entry>(),
            () => EntryExport.All(_store),
            (writer, entries, format) => EntryExport.Write(writer, entries, format),
            ShowLightFeedback);
    }

    /// <summary>
    /// 「粘贴全部」（评审 2026-10-16 F-12）：选中的条目按选中先后、一条一行，贴回打开历史窗口之前所在的
    /// 窗口。回不去（不知道是哪扇、它以管理员身份运行、抢不回前台）就只复制，说清楚让人自己按 Ctrl+V。
    /// </summary>
    private void PasteAll()
    {
        var sequence = Paster?.ClipboardSequence;
        var ids = _selectionOrder.Arrange([.. SelectedItems().Select(item => item.Id)]);
        if (ids.Count == 0)
        {
            ShowLightFeedback("先选中要粘贴的条目。");
            return;
        }

        var entries = ids.Select(id => _store.Get(id)).OfType<Entry>().ToArray();
        if (entries.Length != ids.Count)
        {
            ShowLightFeedback("部分条目已移除，请重新选择。");
            return;
        }
        var batch = BatchPaste.Join(entries);
        if (batch.Pasted == 0)
        {
            ShowLightFeedback(batch.SkippedImages > 0 ? "选中的都是图片，贴不成文字。" : "选中的条目里没有可贴的文字。");
            return;
        }

        var skipped = batch.SkippedImages > 0 ? $"，跳过 {batch.SkippedImages} 张图片" : string.Empty;
        PasteDelivery delivery;
        if (Paster is { } paster && sequence is { } expected)
        {
            delivery = paster.PasteTo(PasteTarget, expected, version => _clipboard?.SetText(batch.Text, version) == true);
        }
        else
        {
            delivery = new(_clipboard?.SetText(batch.Text) == true ? PasteOutcome.CopiedOnly : PasteOutcome.ClipboardUnavailable);
        }

        if (delivery.Copied)
        {
            foreach (var id in batch.IncludedIds)
                SelfWrite(() => _store.BumpUse(id));
        }

        ShowLightFeedback(delivery.Outcome == PasteOutcome.Pasted
            ? $"已按选中顺序贴出 {batch.Pasted} 条{skipped}。"
            : delivery.Feedback($" {batch.Pasted} 条{skipped}"));
    }

    // --- 吸顶分组头 -------------------------------------------------------------------

    private void UpdateSticky()
    {
        if (EntryList.Scroller is not { } scroller || _items.Count == 0
            || scroller.VerticalOffset <= 2)
        {
            StickyHeader.Visibility = Visibility.Collapsed;
            return;
        }

        if (EntryList.GroupAtViewportTop(StickyHeader.Height) is { } key)
        {
            StickyTitle.Text = key;
            StickyHeader.Visibility = Visibility.Visible;
        }
        else
        {
            StickyHeader.Visibility = Visibility.Collapsed;
        }
    }

    private void OnListScrolled(object? sender, ScrollChangedEventArgs e)
    {
        UpdateSticky();

        if (e.VerticalChange <= 0 || !_browser.HasMore)
        {
            return;
        }

        // Fetch the next page slightly before the user reaches the bottom, so
        // scrolling does not stutter at the seam.
        var remaining = e.ExtentHeight - e.VerticalOffset - e.ViewportHeight;
        if (remaining > e.ViewportHeight)
        {
            return;
        }

        var before = _browser.Loaded.Count;
        if (_browser.LoadMore() > 0)
        {
            Append(_browser.Loaded.Skip(before));
            UpdateChrome();
        }
    }

    // --- 动作：复制 / 置顶 / 收藏 ------------------------------------------------------

    /// <summary>
    /// Copy what is selected. Single: the entry's text, or a file entry's
    /// stored paths (never its display label); an image goes out by dragging
    /// — clipboard interop for bitmaps is not this feature's job. Multiple:
    /// texts and file paths joined by blank lines — this window has no paste
    /// target, so that is what"复制全部"means here（§5.2：Enter 复制）.
    /// </summary>
    private void CopySelection()
    {
        var selected = SelectedItems();
        if (selected.Count == 0)
        {
            ShowLightFeedback("先选中一条记录");
            return;
        }

        if (selected.Count > 1)
        {
            var copy = HistoryCopy.Payload(selected);
            if (copy.Included == 0)
            {
                ShowLightFeedback(copy.SkippedImages > 0
                    ? "所选都是图片——图片请逐条拖出另存"
                    : "所选文件条目没有可复制的路径");
                return;
            }

            if (_clipboard?.SetText(copy.Text) != true)
            {
                ShowError("复制失败", "剪贴板被其他程序占用，稍后再试。");
                return;
            }

            // Only the entries that actually made it onto the clipboard were
            // used: images are skipped, and a failed write used nothing.
            foreach (var id in copy.IncludedIds)
            {
                SelfWrite(() => _store.BumpUse(id));
            }

            ShowLightFeedback(copy.HasFiles ? $"已复制 {copy.Included} 条" : $"已复制 {copy.Included} 条文本");
            return;
        }

        var item = selected[0];
        if (item.Kind == EntryKind.Image)
        {
            // The clipboard writer handles text; putting a bitmap back would be
            // a separate piece of interop this feature does not need. Dragging
            // the file out covers what the user actually wants to do with it.
            ShowLightFeedback("图片条目请直接拖出到文件夹另存");
            return;
        }

        var payload = HistoryCopy.Payload([item]);
        if (payload.Included == 0)
        {
            ShowLightFeedback("这个文件条目没有可复制的路径");
            return;
        }

        if (_clipboard?.SetText(payload.Text) != true)
        {
            ShowError("复制失败", "剪贴板被其他程序占用，稍后再试。");
            return;
        }

        // Shiyu suppresses its own clipboard writes, so re-copying would
        // otherwise leave the entry where it was. Moving it to the top is what
        // the user just expressed a preference for.
        SelfWrite(() =>
        {
            _store.BumpUse(item.Id);
            _store.Touch(item.Id, DateTimeOffset.UtcNow);
        });
        ShowLightFeedback("已复制");
    }

    private void OnCopySelected(object sender, RoutedEventArgs e) => CopySelection();

    /// <summary>双击 = 复制（与窄条的双击粘贴同一块肌肉记忆）。</summary>
    private void OnListDoubleClick(object sender, MouseButtonEventArgs e) => CopySelection();

    private void OnTogglePin(object sender, RoutedEventArgs e)
    {
        var selected = SelectedItems();
        if (selected.Count == 0)
        {
            return;
        }

        // A mixed selection reads as "make them all pinned" — 置顶是对一群的
        // 整理动作，不是开关翻转。
        var pin = !MarkState.For(selected, item => item.IsPinned).All;
        foreach (var item in selected)
        {
            SelfWrite(() => _store.SetPinned(item.Id, pin));
        }

        // Reloaded rather than patched in place: pinning changes where the
        // entry belongs in the list, not just how it looks.
        ReloadPreservingSelection();
        ShowLightFeedback(pin ? $"已置顶 {selected.Count} 条" : $"已取消置顶 {selected.Count} 条");
    }

    private void OnToggleFavorite(object sender, RoutedEventArgs e)
    {
        var selected = SelectedItems();
        if (selected.Count == 0)
        {
            return;
        }

        var favorite = !MarkState.For(selected, item => item.Favorite).All;
        foreach (var item in selected)
        {
            SelfWrite(() => _store.SetFavorite(item.Id, favorite));
        }

        ReloadPreservingSelection();
        ShowLightFeedback(favorite ? $"已收藏 {selected.Count} 条" : $"已取消收藏 {selected.Count} 条");
    }

    // --- 标签 -------------------------------------------------------------------------

    /// <summary>弹层关着时不重建长列表，下次打开直接读最新的分组和标签。</summary>
    private void RefreshTagChoices()
    {
        if (_filterPopup is { IsOpen: true })
        {
            RebuildFilterChoices();
        }
    }

    internal void AddTagToSelection(string tag)
    {
        var selected = SelectedItems();
        if (selected.Count == 0 || tag.Trim().Length == 0)
        {
            return;
        }

        foreach (var item in selected)
        {
            SelfWrite(() => _store.AddTag(item.Id, tag.Trim()));
        }

        ReloadPreservingSelection();
        ShowLightFeedback($"已把「{tag.Trim()}」加到 {selected.Count} 条");
    }

    internal void RemoveTagFromSelection(string tag)
    {
        var selected = SelectedItems();
        if (selected.Count == 0)
        {
            return;
        }

        foreach (var item in selected)
        {
            SelfWrite(() => _store.RemoveTag(item.Id, tag));
        }

        ReloadPreservingSelection();
        ShowLightFeedback($"已从 {selected.Count} 条去掉「{tag}」");
    }

    // --- 删除 / 撤销 --------------------------------------------------------------------

    private void OnDeleteSelected(object sender, RoutedEventArgs e) => DeleteSelection();

    /// <summary>
    /// 删除所选：可撤销级（§6.5）不弹框，直接删 + 撤销条。快照先留，原图在
    /// 撤销窗口关闭后才真走——undo 拿不回图片就不是 undo。
    /// </summary>
    private void DeleteSelection()
    {
        var selected = SelectedItems();
        if (selected.Count == 0)
        {
            return;
        }

        var index = EntryList.SelectedIndex;

        var snapshots = new List<(Entry Entry, string? Group)>();
        foreach (var item in selected)
        {
            var snapshot = _store.Get(item.Id);
            var groupName = snapshot is null ? null : _store.GroupOf(snapshot)?.Name;
            SelfWrite(() => _store.Delete(item.Id));
            _browser.Forget(item.Id);
            _items.Remove(item);
            if (snapshot is not null)
            {
                snapshots.Add((snapshot, groupName));
            }
        }

        // Keep the user where they were rather than sending them to the top.
        EntryList.SelectedIndex = Math.Min(Math.Max(index, 0), _items.Count - 1);
        UpdateChrome();
        RefreshTagChoices();

        if (snapshots.Count == 0)
        {
            ShowLightFeedback($"已删除 {selected.Count} 条");
            return;
        }

        OfferUndo(snapshots);
        ShowUndoFeedback($"已删除 {snapshots.Count} 条");
    }

    private List<(Entry Entry, string? Group)>? _undoItems;

    /// <summary>
    /// Kept originals whose undo window already closed but whose file was
    /// still held by another process. Retried on every later commit (and at
    /// close) so a locked file is not silently dropped and left orphaned.
    /// </summary>
    private readonly List<string> _pendingOriginalDeletes = [];

    /// <summary>
    /// Holds a deletion open for five seconds（撤销条的悬停暂停可以延长它——
    /// 暂停就是用户在说"等等"）。The kept-back original file is removed only
    /// when the window closes without an undo, so "撤销" restores everything
    /// the delete took away.
    /// </summary>
    private void OfferUndo(List<(Entry Entry, string? Group)> items)
    {
        // A new delete replaces the undo bar, so the previous batch's undo
        // window closes now. Commit it first: its kept originals would
        // otherwise be forgotten and left on disk forever.
        CommitUndoExpiry();
        _undoItems = items;
    }

    private void CommitUndoExpiry()
    {
        // 翻译记录的删除早已落库，撤销窗口一关，留着的那份就不用了。
        _undoLog = null;

        if (_undoItems is { } items)
        {
            foreach (var (entry, _) in items)
            {
                if (entry.OriginalPath is { Length: > 0 } original)
                {
                    _pendingOriginalDeletes.Add(original);
                }
            }

            _undoItems = null;
        }

        for (var i = _pendingOriginalDeletes.Count - 1; i >= 0; i--)
        {
            if (_images.Delete(_pendingOriginalDeletes[i]))
            {
                _pendingOriginalDeletes.RemoveAt(i);
            }
        }
    }

    private void OnUndoDelete(object sender, RoutedEventArgs e) => UndoDelete();

    private void UndoDelete()
    {
        if (_undoLog is { } records)
        {
            UndoLogDelete(records);
            return;
        }

        if (_undoItems is not { } items)
        {
            return;
        }

        _undoItems = null;
        foreach (var (entry, group) in items)
        {
            SelfWrite(() => _store.ImportEntry(entry, group));
        }

        Reload();
        RefreshTagChoices();
        HideToast();
        ShowLightFeedback($"已恢复 {items.Count} 条");
    }

    /// <summary>
    /// Removes the files behind image entries that are about to go. Returns the
    /// ids whose original could not be removed: their rows must stay so the
    /// file is not orphaned, and a later delete can retry.
    /// </summary>
    private HashSet<long> DeleteOriginalsOf(IEnumerable<Entry> entries)
    {
        var kept = new HashSet<long>();
        foreach (var entry in entries)
        {
            if (entry.OriginalPath is { Length: > 0 } path && !_images.Delete(path))
            {
                kept.Add(entry.Id);
            }
        }

        return kept;
    }

    // --- 危险操作（§6.5 分级确认）--------------------------------------------------------

    /// <summary>「清空全部历史」：不可撤销·全部级——按钮写明条数，先提醒可导出。</summary>
    internal void AskClearAll()
    {
        var total = _store.Count();
        if (total == 0)
        {
            return;
        }

        // Protected entries stay, and the copy says so: a number the user can
        // check beats a surprise after the fact.
        var guard = _settings();
        var keepFavorites = guard.ProtectEntries && guard.ProtectFavorites;
        var keepPinned = guard.ProtectEntries && guard.ProtectPinned;
        var protectedCount = _store.CountProtected(keepFavorites, keepPinned);
        var message = protectedCount > 0
            ? $"将永久删除全部 {total} 条中未受保护的 {total - protectedCount} 条，无法撤销。"
                + $"受收藏/置顶保护的 {protectedCount} 条会保留。"
            : $"将永久删除全部 {total} 条历史记录，无法撤销。";

        // §6.5：按钮 = 动词+数量；默认焦点与 Enter 都落在取消。
        var answer = ContentDialog.Show(
            this,
            "清空全部历史",
            message + "\n想留底的话，可以先到 设置 › 常规 › 备份 导出一份。",
            new ContentDialogButton("取消", ContentDialogButtonStyle.Standard, IsCancelFocus: true),
            new ContentDialogButton($"清空 {total - protectedCount} 条", ContentDialogButtonStyle.Danger));

        if (answer != 1)
        {
            return;
        }

        var locked = DeleteOriginalsOf(_store.ImagesWithOriginals(keepFavorites, keepPinned));
        var removed = 0;
        if (locked.Count == 0)
        {
            SelfWrite(() => removed = _store.DeleteAll(keepFavorites, keepPinned));
        }
        else
        {
            SelfWrite(() => removed = DeleteEntriesExcept(HistoryFilter.None, locked, keepFavorites, keepPinned));
        }

        Reload();
        RefreshTagChoices();
        if (locked.Count > 0)
        {
            HideToast();
            ShowError("部分记录未能删除",
                $"已删除 {removed} 条；{locked.Count} 条的原图文件无法删除，对应记录已保留。"
                + "请关闭占用原图的程序后重试。");
        }
        else
        {
            DetailNotice.IsOpen = false;
            ShowLightFeedback(protectedCount > 0
                ? $"已删除 {removed} 条，保留 {protectedCount} 条受保护"
                : $"已清空 {removed} 条");
        }
    }

    /// <summary>
    /// 「按时间段删除…」（§6.5 不可撤销·有范围）：范围选择搬进对话框（评审
    /// 3.8 P1：页面上四枚一模一样的日期选择正是它挪走的理由），条数实时可见
    /// ——按之前就知道要按掉多少。
    /// </summary>
    internal void AskDeleteRange()
    {
        var from = new DatePicker { Width = 132 };
        var to = new DatePicker { Width = 132, Margin = new Thickness(8, 0, 0, 0) };
        var live = new TextBlock { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        live.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");

        var guard = _settings();
        var keepFavorites = guard.ProtectEntries && guard.ProtectFavorites;
        var keepPinned = guard.ProtectEntries && guard.ProtectPinned;

        (int InRange, int Protected)? RangeCounts()
        {
            if (RangeFromPickers(from, to) is not ({ } start, { } end))
            {
                return null;
            }

            return (
                _store.CountMatching(new HistoryFilter { From = start, To = end }),
                _store.CountProtectedBetween(start, end, keepFavorites, keepPinned));
        }

        void RefreshLive()
        {
            if (RangeCounts() is not { } counts || RangeFromPickers(from, to) is not ({ } rangeStart, { } rangeEnd))
            {
                live.Text = "选好起止日期后，这里会实时显示将删除的条数。";
                return;
            }

            live.Text = counts.Protected > 0
                ? $"{rangeStart:yyyy-MM-dd} 至 {rangeEnd:yyyy-MM-dd} 之间共 {counts.InRange} 条，"
                    + $"其中受收藏/置顶保护的 {counts.Protected} 条会保留。"
                : $"{rangeStart:yyyy-MM-dd} 至 {rangeEnd:yyyy-MM-dd} 之间共 {counts.InRange} 条。";
        }

        from.SelectedDateChanged += (_, _) => RefreshLive();
        to.SelectedDateChanged += (_, _) => RefreshLive();

        var pickers = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        pickers.Children.Add(new TextBlock
        {
            Text = "起",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        });
        pickers.Children.Add(from);
        pickers.Children.Add(new TextBlock
        {
            Text = "止",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 6, 0),
        });
        pickers.Children.Add(to);

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "将永久删除所选时间段内的记录，无法撤销。",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(pickers);
        body.Children.Add(live);
        RefreshLive();

        // 取消拿默认焦点（§6.5）；按钮文案是动词，范围与条数在正文里实时说。
        var answer = ContentDialog.Show(
            this,
            "按时间段删除",
            body,
            new ContentDialogButton("取消", ContentDialogButtonStyle.Standard, IsCancelFocus: true),
            new ContentDialogButton("删除该时间段", ContentDialogButtonStyle.Danger));

        if (answer != 1 || RangeCounts() is not { } counts2 || RangeFromPickers(from, to) is not ({ } start2, { } end2))
        {
            return;
        }

        var locked = DeleteOriginalsOf(_store.ImagesCreatedBetween(start2, end2, keepFavorites, keepPinned));
        var removed = 0;
        if (locked.Count == 0)
        {
            SelfWrite(() => removed = _store.DeleteCreatedBetween(start2, end2, keepFavorites, keepPinned));
        }
        else
        {
            var range = new HistoryFilter { From = start2, To = end2 };
            SelfWrite(() => removed = DeleteEntriesExcept(range, locked, keepFavorites, keepPinned));
        }

        Reload();
        RefreshTagChoices();
        if (locked.Count > 0)
        {
            HideToast();
            ShowError("部分记录未能删除",
                $"已删除 {removed} 条；{locked.Count} 条的原图文件无法删除，对应记录已保留。"
                + "请关闭占用原图的程序后重试。");
        }
        else
        {
            DetailNotice.IsOpen = false;
            ShowLightFeedback(counts2.Protected > 0
                ? $"已删除该时间段，保留 {counts2.Protected} 条受保护"
                : "已删除该时间段");
        }
    }

    /// <summary>
    /// Bulk delete fallback when some originals are locked: walks the same
    /// selection as the one-shot store delete, row by row, sparing the ids
    /// whose original file must stay referenced. Protection is still checked
    /// at write time by <see cref="EntryStore.Delete(long, bool, bool)"/>.
    /// </summary>
    private int DeleteEntriesExcept(
        HistoryFilter filter, IReadOnlySet<long> kept, bool keepFavorites, bool keepPinned)
    {
        const int batchSize = 200;
        var removed = 0;
        PageCursor? after = null;
        while (true)
        {
            var batch = _store.Find(filter, batchSize, after);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var entry in batch)
            {
                if (!kept.Contains(entry.Id) && _store.Delete(entry.Id, keepFavorites, keepPinned))
                {
                    removed++;
                }
            }

            if (batch.Count < batchSize)
            {
                break;
            }

            after = PageCursor.Of(batch[^1]);
        }

        return removed;
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) RangeFromPickers(DatePicker from, DatePicker to)
    {
        if (from.SelectedDate is not { } f || to.SelectedDate is not { } t)
        {
            return (null, null);
        }

        if (t < f)
        {
            (f, t) = (t, f);
        }

        // Whole days, inclusive: a user picking the same date twice means that
        // day, not the single instant at midnight.
        var now = DateTimeOffset.Now;
        return (
            new DateTimeOffset(f.Date, now.Offset),
            new DateTimeOffset(t.Date.AddDays(1).AddTicks(-1), now.Offset));
    }

    // --- 拖出 ------------------------------------------------------------------------------

    /// <summary>
    /// The press that may become a file drag (appa03-F003): only a single
    /// left press on a draggable image row, not its scrollbar or a template
    /// child that handles presses itself (the multi-select checkbox). Cleared
    /// on release and before the modal drag loop so one press drags once.
    /// </summary>
    private readonly HistoryDrag _listDrag = new();

    private void OnListPressed(object sender, MouseButtonEventArgs e)
        => _listDrag.Press(
            e.GetPosition(EntryList),
            ItemsControl.ContainerFromElement(EntryList, (DependencyObject)e.OriginalSource)
                is ListBoxItem { DataContext: EntryItem pressed } ? pressed : null,
            grip: DragGrip.IsGrip(e.OriginalSource, EntryList),
            e.ClickCount,
            Keyboard.Modifiers);

    private void OnListReleased(object sender, MouseButtonEventArgs e) => _listDrag.Release();

    /// <summary>
    /// Starts a file drag for an image entry, so it can be dropped straight
    /// into Explorer or another application. The original is already a real
    /// file on disk — an ordinary file drag. Only movement beyond the
    /// system's drag distance starts it; everything shorter stays a click.
    /// </summary>
    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_listDrag.Move(e.LeftButton == MouseButtonState.Pressed, e.GetPosition(EntryList)) is not { } item)
        {
            return;
        }

        var files = new System.Collections.Specialized.StringCollection { item.OriginalPath! };
        var payload = new DataObject();
        payload.SetFileDropList(files);

        e.Handled = true;
        DragDrop.DoDragDrop(EntryList, payload, DragDropEffects.Copy);
    }

    // --- 行视图模型 --------------------------------------------------------------------------

}

/// <summary>
/// History copy payload（appa03-F008）：text entries contribute their text, file
/// entries their stored paths — never the display label — and images are
/// skipped (they go out by dragging). Multi entries are joined by a blank line,
/// matching the window's "复制全部" convention.
/// </summary>
internal sealed record HistoryCopyPayload(string Text, int Included, int SkippedImages, bool HasFiles)
{
    /// <summary>Ids that actually contributed text: the only entries a copy used.</summary>
    public IReadOnlyList<long> IncludedIds { get; init; } = [];
}

internal static class HistoryCopy
{
    public static HistoryCopyPayload Payload(IReadOnlyList<EntryItem> selected)
    {
        var parts = new List<string>();
        var includedIds = new List<long>();
        var skipped = 0;
        var hasFiles = false;
        foreach (var item in selected)
        {
            if (item.Kind == EntryKind.Image)
            {
                skipped++;
                continue;
            }

            if (item.Kind == EntryKind.Files)
            {
                var paths = string.Join(Environment.NewLine, item.Files);
                if (paths.Length == 0)
                {
                    continue;
                }

                hasFiles = true;
                parts.Add(paths);
                includedIds.Add(item.Id);
                continue;
            }

            parts.Add(item.Text);
            includedIds.Add(item.Id);
        }

        return new HistoryCopyPayload(
            string.Join(Environment.NewLine + Environment.NewLine, parts), parts.Count, skipped, hasFiles)
        {
            IncludedIds = includedIds,
        };
    }
}

/// <summary>
/// 历史图片行拖出的按下状态机（appa03-F003）：按下时只记一次起点，必须是
/// 单次、无修饰键、按在可拖行本体上（不是滚动条或自带按下处理的行内控件）；
/// 挪过系统最小拖动距离才交出条目，交出即清空（一次按下只拖一次）。
/// </summary>
internal sealed class HistoryDrag
{
    private (Point Origin, EntryItem Item)? _armed;

    public bool Armed => _armed is not null;

    public void Press(Point origin, EntryItem? row, bool grip, int clickCount, ModifierKeys modifiers)
    {
        _armed = null;
        if (clickCount != 1 || modifiers != ModifierKeys.None || !grip || row is not { CanDrag: true } item)
        {
            return;
        }

        _armed = (origin, item);
    }

    public void Release() => _armed = null;

    /// <summary>Returns the row to drag, or null while still a click / after the one shot.</summary>
    public EntryItem? Move(bool pressed, Point here)
    {
        if (!pressed)
        {
            _armed = null;
            return null;
        }

        if (_armed is not { } armed || !ExceedsThreshold(armed.Origin, here))
        {
            return null;
        }

        _armed = null;
        return armed.Item.CanDrag ? armed.Item : null;
    }

    public static bool ExceedsThreshold(Point origin, Point here)
        => !(Math.Abs(here.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(here.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance);
}

/// <summary>
/// A row's read-only view of an entry（命名空间级：列表控件与窗口都要按它分派
/// 行高/分组）。GroupKey drives the date grouping; the rest is what the row
/// template binds.
/// </summary>
internal sealed record EntryItem(
    long Id,
    string Text,
    string? SourceApp,
    string Preview,
    string Meta,
    ImageSource? Thumbnail,
    ImageSource? Icon,
    string? OriginalPath,
    bool IsPinned,
    EntryKind Kind = EntryKind.Text,
    long? TranslatedFrom = null)
{
    public bool Favorite { get; init; }
    public ExpressionInfo? Expression { get; init; }

    /// <summary>文件条目的真实路径（Entry.Files）：复制用时它才是内容，Text 只是显示标签。</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    public DateTimeOffset CreatedAt { get; init; }

    public IReadOnlyList<SearchHighlight>? SearchHits { get; init; }

    /// <summary>置顶条目先于一切日期（页游标先排 pinned）。</summary>
    public string GroupKey { get; init; } = HistoryGroups.Earlier;

    public Visibility PinVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StarVisibility => Favorite ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ThumbnailVisibility =>
        Thumbnail is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>「来源图标」开着（用户需求 2026-10-14）：图标那一格在不在行上。</summary>
    public bool ShowIcon { get; init; } = true;

    public Visibility IconVisibility =>
        Icon is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// 图标那一格：开关关着就收起；开着而取不到图标时留着空格，各行的正文仍对齐（用户需求
    /// 2026-10-14：什么都不放，不再拿拾语的标志顶上——来源应用名本来就写在说明行里）。
    /// </summary>
    public Visibility IconSlotVisibility => ShowIcon ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>True while the full-size image is still on disk.</summary>
    public bool CanDrag => OriginalPath is { Length: > 0 } path && File.Exists(path);

    public static EntryItem From(
        Entry entry, EntryBlobs? payload, Func<string?, ImageSource?> iconOf, bool showIcon, HistoryQuery? query)
    {
        var source = string.IsNullOrEmpty(entry.SourceApp) ? "未知来源" : entry.SourceApp;

        // 元信息行（§6.4）：相对时间 · 来源 · 字数；图片"宽×高"、文件"N 个"。
        var now = DateTimeOffset.UtcNow;
        var when = RelativeTime.For(entry.CreatedAt, now);
        var tail = entry.Kind switch
        {
            // 图里认出过文字的（评审 2026-10-16 F-07），行上多一句「含文字」。
            EntryKind.Image when entry.ImageWidth > 0 => entry.OcrText is { Length: > 0 }
                ? $"{entry.ImageWidth}×{entry.ImageHeight} · 含文字"
                : $"{entry.ImageWidth}×{entry.ImageHeight}",
            EntryKind.Files => $"{entry.Files.Count} 个",
            _ when entry.Expression is { } pair => ExpressionUi.Label(pair),
            _ => $"{entry.Text.Length} 字",
        };

        return new EntryItem(
            entry.Id,
            entry.Text,
            entry.SourceApp,
            ListPreview.History(entry.Text),
            $"{when}  ·  {source}  ·  {tail}",
            AppIconCache.Decode(payload?.ThumbnailPng, pixelWidth: 240),
            showIcon ? iconOf(entry.SourceApp) : null,
            entry.OriginalPath,
            entry.IsPinned,
            entry.Kind,
            entry.TranslatedFrom)
        {
            ShowIcon = showIcon,
            Expression = entry.Expression,
            SearchHits = query?.Highlights(entry),
            Favorite = entry.Favorite,
            Files = entry.Files,
            CreatedAt = entry.CreatedAt,
            GroupKey = entry.IsPinned
                ? HistoryGroups.Pinned
                : entry.IsExactSearchHit ? HistoryGroups.ExactMatch
                : HistoryGroups.DateKeyOf(entry.CreatedAt, now),
        };
    }
}
