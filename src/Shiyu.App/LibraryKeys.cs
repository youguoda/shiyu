using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 管理窗的键盘模型（票 24 / UI 报告 §5.2）：与窄条一套动词、跨窗同键，只有
/// 两处有意不同——常规窗没有粘贴目标，Enter 是"复制"；Tab 留给焦点导航
/// （可访问性底线），标签改用 T。Esc 逐层的决策住在 Core 的
/// <see cref="LibraryKeyboard"/>；本文件接线到窗口，并管键帽态（按住 Ctrl
/// 命令栏原位换键帽）与键位速查。
/// </summary>
public partial class LibraryWindow
{
    /// <summary>锚点（非扩展选择的落点）与游标（Shift 扩选的移动端）。</summary>
    private int _anchor = -1;

    private int _lead = -1;

    /// <summary>程序化选择期间不让 OnSelectionChanged 重置锚点。</summary>
    private bool _movingSelection;

    private bool _keyHintsOn;

    /// <summary>Focus sits in a text field: letters belong to it, arrows move its caret.</summary>
    private static bool IsTyping => Keyboard.FocusedElement is TextBox;

    // --- 键位速查表（§5.2）-----------------------------------------------------------
    //
    // 全部行从 Core 的 KeyMap 渲染（键位即数据，票 25 收编）：管理窗速查 =
    // ForSurface(Library)，键 = EffectiveKey。改键只改 KeyMap 一处，窄条/
    // 设置/托盘/引导的速查同步变——这里不再有自己的静态表。

    private void ShowCheatSheet() => CreateCheatSheet().ShowDialog();

    private Window CreateCheatSheet()
    {
        var sheet = new Window
        {
            Title = "键位速查 · 历史",
            Width = 400,
            MaxHeight = Math.Clamp(ActualHeight - 32, 320, 720),
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        sheet.SetResourceReference(Window.BackgroundProperty, "Brush.Background");
        sheet.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.Text");
        sheet.SetResourceReference(System.Windows.Documents.TextElement.FontFamilyProperty, "Font.Ui");
        sheet.SetResourceReference(System.Windows.Documents.TextElement.FontSizeProperty, "Type.Body");
        sheet.Content = new ScrollViewer
        {
            Padding = new Thickness(16, 12, 16, 16),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _logPageActive
                ? KeyMapCard.Build(KeySurface.TranslationLog, KeySurface.Library)
                : KeyMapCard.Build(KeySurface.Library, KeySurface.TranslationLog),
        };
        sheet.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            sheet.Close();
        };
        return sheet;
    }

    // --- 键帽态（§5.2：按住 Ctrl，命令栏原位换键帽）----------------------------------

    private (Button Button, string Key, object? Content, bool Saved)[]? _hintButtons;

    private static ContentControl MakeKeyCap(string key)
    {
        var cap = new ContentControl { Content = key };
        cap.SetResourceReference(StyleProperty, "KeyCap");
        return cap;
    }

    /// <summary>
    /// 按住 Ctrl：每个有快捷键的命令栏按钮原位把内容换成键帽——换内容不动
    /// 布局（按钮尺寸固定），松手还原，零位移教学。键从 KeyMap 取（回落
    /// 口径与速查/自动化名同一处），改键只改 Core 那张表。
    /// </summary>
    private void SetKeyHints(bool on)
    {
        if (_keyHintsOn == on)
        {
            return;
        }

        _keyHintsOn = on;

        // (按钮, 动作 Id)：键位运行时从 KeyMap 解析；无键的动作（理论上
        // 不出现在命令栏）直接跳过，不硬编码字母。
        (Button, string)[] slots =
        [
            (CopyButton, "copy"),
            (PinButton, "pin"),
            (FavoriteButton, "favorite"),
            (TagButton, "tag"),
            (DeleteButton, "delete"),
        ];

        _hintButtons ??= slots
            .Select(slot => (slot.Item1, Key: KeyMap.HintKey(slot.Item2, KeySurface.Library) ?? string.Empty,
                Content: (object?)null, Saved: false))
            .Where(slot => slot.Key.Length > 0)
            .ToArray();

        for (var i = 0; i < _hintButtons.Length; i++)
        {
            var slot = _hintButtons[i];
            if (on && !slot.Saved)
            {
                slot.Content = slot.Button.Content;
                slot.Saved = true;
                _hintButtons[i] = slot;
            }

            slot.Button.Content = on ? MakeKeyCap(slot.Key) : slot.Content;
        }
    }

    // --- 主键处理 ----------------------------------------------------------------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        => HandleLibraryKey(e, Keyboard.Modifiers);

    private void HandleLibraryKey(KeyEventArgs e, ModifierKeys modifiers)
    {
        // 只把列表中的字母动作从 IME 还原出来。候选确认、取消和移动都不是历史操作。
        if (e.Handled || (e.Key == Key.ImeProcessed && (IsTyping
            || e.ImeProcessedKey is not (>= Key.A and <= Key.Z))))
        {
            return;
        }

        if (e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            SetKeyHints(true);
            return;
        }

        // 中文 IME 打开时，字母键以 Key.ImeProcessed 报达（真实键在
        // ImeProcessedKey 里）——键位模型认"用户按了哪个键"，不认输入法
        // 替他转的这一手。母语用户是这个窗的主力，字母动作不能只在英文
        // 输入法下活着。（窄条同形问题记给票 25 的 KeyMap 收编。）
        // 带 Alt 的组合同形归一：e.Key 报 Key.System，真实键在 SystemKey。
        var key = e.Key switch
        {
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.System => e.SystemKey,
            _ => e.Key,
        };
        var none = modifiers == ModifierKeys.None;

        // 两个列表都只认单独的 Enter。组合键留给当前控件，不换焦点、不写剪贴板。
        if (key == Key.Enter && !none) return;

        // 长按一次不得跨行删除，回车从搜索框进入列表后也不能因自动重复就复制。
        if (e.IsRepeat && (key == Key.Enter || (none && !IsTyping && key is Key.D or Key.Delete or Key.S or Key.P)))
        {
            e.Handled = true;
            return;
        }

        // A button owns its keys on both tabs. A Delete or letter shortcut
        // here must not act on a selected history row behind the button.
        if ((e.OriginalSource is ButtonBase || Keyboard.FocusedElement is ButtonBase)
            && (key is Key.Enter or Key.Space or Key.Delete || none && key is >= Key.A and <= Key.Z))
        {
            return;
        }

        // Ctrl+Tab 换页（KeyMap "switch-page"）。
        if (key == Key.Tab && modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            CloseAllMenus();
            SwitchPage(log: !_logPageActive);
            return;
        }

        // 翻译记录页有自己的一小套键（LibraryTranslationLog）：历史页的键在那里没有对象，
        // 让它们越界就是对着看不见的列表置顶、删除。
        if (_logPageActive)
        {
            if (key == Key.F1 && none)
            {
                e.Handled = true;
                if (!e.IsRepeat) ShowCheatSheet();
                return;
            }
            OnLogPageKeyDown(e, key, modifiers);
            return;
        }

        // 弹层里的方向键、空格等属于筛选控件。
        if (_filterPopup is { IsOpen: true } && key != Key.Escape)
        {
            return;
        }

        if (_searchDebounce.IsEnabled && key is Key.Enter or Key.Up or Key.Down)
        {
            ApplyFilter();
        }

        switch (key)
        {
            case Key.F when modifiers == ModifierKeys.Control:
                e.Handled = true;
                SearchBox.Focus();
                SearchBox.SelectAll();
                break;

            case Key.W when modifiers == ModifierKeys.Control:
                // 关窗是明确动作（Esc 到最后一层为止，§5.2）。
                e.Handled = true;
                CommitUndoExpiry();
                Close();
                break;

            case Key.A when modifiers == ModifierKeys.Control && !IsTyping:
                e.Handled = true;
                EntryList.SelectAll();
                break;

            case Key.F6:
                e.Handled = true;
                CycleFocus();
                break;

            case Key.F1 when none:
            case Key.OemQuestion when !IsTyping && modifiers is ModifierKeys.None or ModifierKeys.Shift:
                e.Handled = true;
                if (!e.IsRepeat) ShowCheatSheet();
                break;

            case Key.Escape:
                e.Handled = true;
                StepEscape();
                break;

            // ↑↓ 走列表，即便焦点还在搜索框（呼出后它就在那）——单词行没有
            // 自己的行间导航可让。
            case Key.Up when modifiers is not ModifierKeys.Alt:
                e.Handled = true;
                MoveSelection(-1, modifiers == ModifierKeys.Shift);
                break;

            case Key.Down when modifiers is not ModifierKeys.Alt:
                e.Handled = true;
                MoveSelection(+1, modifiers == ModifierKeys.Shift);
                break;

            case Key.Enter:
                if (Keyboard.FocusedElement == SearchBox)
                {
                    // 搜索中回车：落进列表，下一发 Enter 才是复制。
                    e.Handled = true;
                    EntryList.Focus();
                }
                else if (!IsTyping)
                {
                    e.Handled = true;
                    CopySelection();
                }

                break;

            // 按住 Space 预览（§5.2 与窄条同键；松开即关）。搜索框里有词时
            // Space 还是空格。
            case Key.Space when none && (!IsTyping || SearchBox.Text.Length == 0):
                e.Handled = true;
                OpenPreview();
                break;

            case Key.D or Key.Delete when !IsTyping && none:
                e.Handled = true;
                DeleteSelection();
                break;

            case Key.Z when !IsTyping
                && modifiers is ModifierKeys.None or ModifierKeys.Control:
                e.Handled = true;
                UndoDelete();
                break;

            case Key.C when !IsTyping && none:
                e.Handled = true;
                CopySelection();
                break;

            case Key.P when !IsTyping && none:
                e.Handled = true;
                OnTogglePin(this, new RoutedEventArgs());
                break;

            case Key.S when !IsTyping && none:
                e.Handled = true;
                OnToggleFavorite(this, new RoutedEventArgs());
                break;

            case Key.N when !IsTyping && none:
                e.Handled = true;
                EditNoteSelection();
                break;

            case Key.G when !IsTyping && none:
                e.Handled = true;
                OpenGroupMenu();
                break;

            case Key.T when !IsTyping && none:
                e.Handled = true;
                OpenTagMenu();
                break;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        // 松开 Space 只收 Space 打开的东西；Esc 也能关，同层。
        if (e.Key is Key.Space)
        {
            ClosePreview();
        }

        if (e.Key is Key.LeftCtrl or Key.RightCtrl && _keyHintsOn
            && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            SetKeyHints(false);
        }
    }

    /// <summary>Esc 逐层（决策在 Core 的 LibraryKeyboard）：预览 → 搜索词 → 筛选 token 逐个弹；最后一层不关窗。</summary>
    private void StepEscape()
    {
        // 焦点仍在主窗时按 Esc 也先收筛选弹层，下一次才轮到搜索词和 token。
        if (_filterPopup is { IsOpen: true })
        {
            _filterPopup.IsOpen = false;
            FilterButton.Focus();
            return;
        }

        if (_tagPopup is { IsOpen: true }
            || _groupPopup is { IsOpen: true } || _morePopup is { IsOpen: true }
            || _aiPopup is { IsOpen: true })
        {
            return;
        }

        if (!_previewOpen && ClearAiReview())
        {
            EntryList.Focus();
            return;
        }

        switch (LibraryKeyboard.NextEscape(
            previewOpen: _previewOpen,
            hasQuery: SearchBox.Text.Length > 0,
            filterCount: _tokenOrder.Count))
        {
            case LibraryEscapeAction.ClosePreview:
                ClosePreview();
                break;

            case LibraryEscapeAction.ClearQuery:
                SearchBox.Clear();
                ApplyFilter();
                break;

            case LibraryEscapeAction.PopNewestFilter:
                PopNewestToken();
                break;

            case LibraryEscapeAction.Stay:
                // 最后一层：到此为止，窗不关（关窗是 Ctrl+W 的明确动作）。
                break;
        }
    }

    /// <summary>F6 在 头部搜索 → 列表 → 详情 之间循环（§5.2）。</summary>
    private void CycleFocus()
    {
        var target = FocusRegionCycle.Next(
            inSearch: IsFocusWithin(SearchBox),
            inList: IsFocusWithin(EntryList),
            detailVisible: DetailPane.Visibility == Visibility.Visible,
            inDetail: IsFocusWithin(DetailPane));
        switch (target)
        {
            case FocusRegion.Search:
                SearchBox.Focus();
                break;
            case FocusRegion.List:
                EntryList.Focus();
                break;
            case FocusRegion.Detail:
                // DetailPane 自身可聚焦（XAML Focusable=True，不入 Tab 顺序），
                // 这样空态、批量面板与单选正文都是同一个“详情”停靠点。
                DetailPane.Focus();
                break;
        }
    }

    private bool IsFocusWithin(FrameworkElement element)
        => Keyboard.FocusedElement is DependencyObject focused
            && (ReferenceEquals(focused, element) || element.IsAncestorOf(focused));

    /// <summary>
    /// ↑↓ 的程序化选择：非扩展 = 单选移动（锚点随行）；Shift = 锚点不动、
    /// 游标走，选中 = 锚点..游标。比 ListBox 原生导航多做的事：焦点不在
    /// 列表里（搜索框）时也走同一套。
    /// </summary>
    private void MoveSelection(int delta, bool extend)
    {
        if (_items.Count == 0)
        {
            return;
        }

        if (_anchor < 0 || _lead < 0)
        {
            _anchor = _lead = Math.Max(EntryList.SelectedIndex, 0);
        }

        _movingSelection = true;
        try
        {
            if (!extend)
            {
                _anchor = _lead = Math.Clamp(_lead + delta, 0, _items.Count - 1);
                EntryList.SelectedItems.Clear();
                EntryList.SelectedItems.Add(_items[_lead]);
            }
            else
            {
                _lead = Math.Clamp(_lead + delta, 0, _items.Count - 1);
                EntryList.SelectedItems.Clear();
                var low = Math.Min(_anchor, _lead);
                var high = Math.Max(_anchor, _lead);
                for (var i = low; i <= high; i++)
                {
                    EntryList.SelectedItems.Add(_items[i]);
                }
            }

            EntryList.ScrollIntoView(_items[_lead]);
        }
        finally
        {
            _movingSelection = false;
        }
    }
}

/// <summary>F6 循环的落点（appa03-F002）：头部搜索 → 列表 → 详情（可见时）→ 头部搜索。</summary>
internal enum FocusRegion
{
    Search,
    List,
    Detail,
}

/// <summary>
/// F6 区域循环的纯决策（由 <see cref="LibraryWindow.CycleFocus"/> 调用）：
/// 焦点在搜索框 → 列表；在列表（或窗外）→ 详情（可见时；不可见直接回搜索）；
/// 在详情里的任何控件（或详情容器本身）→ 搜索。用“焦点是否落在该区域子树内”
/// 而不是“Focus 对象是否等于容器”，才能从详情里的正文/按钮按 F6 离开详情。
/// </summary>
internal static class FocusRegionCycle
{
    public static FocusRegion Next(bool inSearch, bool inList, bool detailVisible, bool inDetail)
    {
        if (inSearch)
        {
            return FocusRegion.List;
        }

        if (inList)
        {
            return detailVisible ? FocusRegion.Detail : FocusRegion.Search;
        }

        return inDetail ? FocusRegion.Search : (detailVisible ? FocusRegion.Detail : FocusRegion.Search);
    }
}
