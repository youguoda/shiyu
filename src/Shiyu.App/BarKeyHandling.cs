using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Shiyu.Core;

namespace Shiyu.App;

internal partial class BarWindow
{
    // --- keyboard model --------------------------------------------------------

    /// <summary>Rows as displayed: pinned first, then the rest. Number keys and navigation count these.</summary>
    private IEnumerable<BarCard> VisibleRows => _pinned.Concat(_cards);

    private BarCard RowAt(int index) => index < _pinned.Count ? _pinned[index] : _cards[index - _pinned.Count];

    /// <summary>Focus sits in a text field: letters belong to it, arrows move its caret.</summary>
    private static bool IsTyping
        => Keyboard.FocusedElement is TextBox;

    /// <summary>此刻是在搜、在挑，还是在别的输入框里（见 <see cref="BarKeyboard.Focus"/>）。</summary>
    private BarKeyboard.Focus KeyFocus
        => ReferenceEquals(Keyboard.FocusedElement, SearchBox) ? BarKeyboard.Focus.Search
            : IsTyping ? BarKeyboard.Focus.OtherField
            : BarKeyboard.Focus.List;

    private bool HasQuery => SearchBox.Text.Length > 0;

    // 自动聚焦时保留编号直贴；一旦明确搜索，删到空串也不把下一个数字误当粘贴。
    private bool _explicitSearch;
    private bool _composingSearch;

    private void SetSearchIntent(bool searching)
    {
        _explicitSearch = searching;
        InputProps.SetPlaceholder(SearchBox, searching ? "搜索文字或数字…" : "搜索…");
    }

    private void FocusSearch()
    {
        SetSearchIntent(true);
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnSearchPressed(object sender, MouseButtonEventArgs e) => SetSearchIntent(true);

    private bool UseRowNumber(ModifierKeys modifiers)
        => BarKeyboard.DigitPastes(KeyFocus, HasQuery, _explicitSearch,
            plain: modifiers == ModifierKeys.None, controlOnly: modifiers == ModifierKeys.Control);

    /// <summary>卡片动作字母这一下算不算动作（规则在 <see cref="BarKeyboard.LetterActs"/>）。</summary>
    private bool LetterActs(bool isCopy = false)
        => BarKeyboard.LetterActs(
            KeyFocus,
            plain: Keyboard.Modifiers == ModifierKeys.None,
            controlOnly: Keyboard.Modifiers == ModifierKeys.Control,
            searchHasSelection: SearchBox.SelectionLength > 0,
            isCopy);

    /// <summary>
    /// 转进「挑」：焦点从搜索框交给卡片列表，字母从此是卡片动作，搜索框的光标也就不闪了。点卡片、
    /// 搜索框空着时按 ↑↓ 走这里（用户需求 2026-10-22）。
    /// </summary>
    private void StartPicking()
    {
        SetSearchIntent(false);
        if (KeyFocus == BarKeyboard.Focus.Search)
        {
            (_cards.Count == 0 && _pinned.Count > 0 ? PinnedList : Cards).Focus();
        }
    }

    /// <summary>回到「搜」：焦点交还搜索框，光标落在末尾，接下来的字接着打进去。</summary>
    private void ResumeSearch()
    {
        SetSearchIntent(true);
        SearchBox.Focus();
        SearchBox.CaretIndex = SearchBox.Text.Length;
    }

    /// <summary>挑的时候按下会出字的键（不是卡片动作的字母、标点、IME 的字）：该回去搜了。</summary>
    private static bool TypesText(Key key)
        => (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0
            && (key is >= Key.A and <= Key.Z
                || key is >= Key.D0 and <= Key.D9
                || key is >= Key.NumPad0 and <= Key.NumPad9
                || key is >= Key.Oem1 and <= Key.OemBackslash
                || key is Key.Multiply or Key.Add or Key.Subtract or Key.Decimal or Key.Divide);

    /// <summary>
    /// There is always an active row while any row exists, so Enter and the
    /// letter actions always have something definite to act on.
    /// </summary>
    private void EnsureActiveItem()
    {
        if (_selected is { } card && (_cards.Contains(card) || _pinned.Contains(card)))
        {
            return;
        }

        Select(VisibleRows.FirstOrDefault());
    }

    private void Move(int delta)
    {
        var count = _pinned.Count + _cards.Count;
        if (count == 0)
        {
            return;
        }

        // Use the owning viewport, not the pin flag: ranked search results
        // after the first ordinary hit also belong to the main list.
        var current = -1;
        if (_selected is { } card)
        {
            current = _pinned.IndexOf(card);
            if (current < 0)
            {
                var index = _cards.IndexOf(card);
                if (index >= 0) current = _pinned.Count + index;
            }
        }
        var next = Math.Clamp(current + delta, 0, count - 1);
        var row = RowAt(next);
        Select(row);
        (next < _pinned.Count ? PinnedList : Cards).ScrollIntoView(row);

        // Noted, not followed: the panel waits for the selection to settle so
        // it glides to a still target instead of chasing a scrolling one.
        RunPreviewCommand(_previewPolicy.SelectionMoved(row.Id));
    }

    // --- key hints (ticket 14) -------------------------------------------------

    private bool _keyHintsOn;

    internal bool KeyHintsOn => _keyHintsOn;

    /// <summary>
    /// Hold Ctrl and every actionable icon swaps in place for the key that
    /// drives it — the whole keyboard model taught at the place it applies,
    /// for exactly as long as the user asks.
    /// </summary>
    internal void SetKeyHints(bool on)
    {
        if (_keyHintsOn == on)
        {
            return;
        }

        _keyHintsOn = on;
        SearchKeyBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateKindCaps();
        FavoriteKeyBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        TagKeyBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

        // 帽替内容（见 BarWindow.xaml 的同名注释）：标签下拉的复合脚印
        // （图标+名称+箭头）比键帽宽，帽盖上去会露碎片——帽在时收起内容，
        // 按钮收缩成帽本身的大小。
        TagContent.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

        foreach (var container in RealizedContainers())
        {
            ApplyKeyHintsTo(
                container.DataContext as BarCard,
                Tree.FindDescendant<RowKeyBadge>(container),
                Tree.FindDescendant<ActionTray>(container));

            // Links and emails dress as clickable for exactly as long as the
            // modifier that opens them is held. On release the resource
            // reference is restored rather than a local colour set, so theme
            // changes keep reaching these texts.
            if (Tree.FindDescendant<EntryBodyText>(container) is { } body)
            {
                var clickable = on
                    && ((FrameworkElement)container).DataContext is BarCard { IsOpenable: true };

                if (clickable)
                {
                    body.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
                    body.TextDecorations = System.Windows.TextDecorations.Underline;
                }
                else
                {
                    body.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
                    body.TextDecorations = null;
                }
            }
        }
    }

    /// <summary>
    /// One row's hint state — also called for rows realized while Ctrl is
    /// already down, so recycled rows arrive pre-badged rather than blank.
    /// </summary>
    internal void ApplyKeyHintsTo(BarCard? card, RowKeyBadge? badge, ActionTray? tray)
    {
        if (badge is not null)
        {
            badge.Visibility = _keyHintsOn && card?.RowKeyText is not null
                ? Visibility.Visible : Visibility.Collapsed;
        }

        tray?.ShowHints(_keyHintsOn);
    }

    /// <summary>
    /// The ←→ cap sits ON the checked chip, replacing its glyph（§6.1 键帽：
    /// 追加到行尾正是它被裁成横线的原因，也推动第 2 行其余控件位移）。
    /// Selection moves（←→ cycling while Ctrl is held）move the cap with it.
    /// </summary>
    private void UpdateKindCaps()
    {
        for (var i = 0; i < _kindChips.Length && i < _kindCaps.Length; i++)
        {
            _kindCaps[i].Visibility =
                _keyHintsOn && _kindChips[i].IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private IEnumerable<BarCardContainer> RealizedContainers()
    {
        foreach (var item in _pinned.Concat(_cards))
        {
            if (PinnedList.ItemContainerGenerator.ContainerFromItem(item) is BarCardContainer pinned)
            {
                yield return pinned;
            }

            if (Cards.ItemContainerGenerator.ContainerFromItem(item) is BarCardContainer rest)
            {
                yield return rest;
            }
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        // Releasing Space takes down only what Space opened — a hover preview
        // under the pointer keeps its own rules. The guard is loose on
        // purpose: focus may have wandered between press and release.
        if (e.Key is Key.Space)
        {
            RunPreviewCommand(_previewPolicy.SpaceUp());
        }

        if (e.Key is Key.LeftCtrl or Key.RightCtrl && _keyHintsOn
            && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            SetKeyHints(false);
        }
    }

    /// <summary>
    /// Losing focus while Ctrl is still down — Ctrl+Tab, a notification
    /// stealing the click — means the release event never arrives. The
    /// badges come in now, or they stay forever.
    ///
    /// 没钉住时另有含义（票 26；用户需求 2026-10-10 起看「常驻钉住」）：失焦
    /// 即隐——点别处就是"用完了"。只隐藏，不还原前台：焦点此刻正落在用户点
    /// 下去的窗口上，Restore 只会把它抢回来（UI 报告 §3.7 问题 1）。收尾规格
    /// 与其余隐藏原因相同（轻量开就进轻量），差异只在这一个"不拽回"。钉住了
    /// 就留在原地。
    /// </summary>
    private void OnLostFocus(object sender, EventArgs e)
    {
        if (_summoned && !_settings.BarPinned && IsVisible)
        {
            HideAfterFocusLost();
            return;
        }

        SetKeyHints(false);
    }

    /// <summary>
    /// The unpinned bar's focus-loss exit: the full hide teardown (preview down,
    /// teaching row down, refresh policy's Hidden — reason FocusLost so the
    /// "every reason pays the same" invariant stays testable), minus the
    /// foreground restore the deliberate exits do.
    /// </summary>
    internal void HideAfterFocusLost()
    {
        // Losing focus may take the Ctrl key-up with it (Ctrl+Tab, another
        // window stealing activation). Clear the hint state here, before the
        // unpinned early exit used to skip it — otherwise badges and tray
        // letters stay stale on the next summon (appa02-F002).
        SetKeyHints(false);

        // Dismiss clears the flag itself; doing it here first keeps this path
        // terminal even if a re-entrant Deactivated arrives mid-hide.
        _summoned = false;

        RunPreviewCommand(_previewPolicy.BarHidden());
        DismissFirstUseHint();
        Hide();
        RunRefresh(_refreshPolicy.Hidden(BarHideReason.FocusLost));
    }

    private void FocusCommand(UIElement target)
    {
        FocusManager.SetFocusedElement(this, target);
        if (IsActive) target.Focus();
    }

    internal bool RouteCommandKey(KeyEventArgs e)
    {
        // Holding Ctrl is the hint gesture itself. When focus is on a kind
        // chip or the favourite star (a focusable ToggleButton), the command
        // route below would swallow LeftCtrl/RightCtrl before OnPreviewKeyDown
        // reaches SetKeyHints(true). Let modifier keys fall through; the
        // Ctrl+letter shortcuts still take the button-owned route (ADR-0016).
        if (e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            return false;
        }

        var command = e.OriginalSource as ButtonBase;
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.F6 && modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                if (command is not null) SetSearchIntent(true);
                FocusCommand(command is null ? BrandButton : SearchBox);
            }
            return true;
        }
        if (command is null || e.Key == Key.Escape
            || e.Key == Key.F && modifiers == ModifierKeys.Control) return false;

        // Enter and Space activate the actual button. Never let digit, paste,
        // preview or delete shortcuts fall through to an unrelated card here.
        if (e.Key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            e.Handled = true;
            ButtonBase[] order = [BrandButton, PinToggle, SettingsButton, .. _kindChips, FavoriteOnly,
                TagFilter, SubtypeButton, ClearFilters, .. GroupRow.Children.OfType<ButtonBase>(), EmptyClear, UndoButton];
            var available = order.Where(b => b.IsVisible && b.IsEnabled && b.Focusable).ToArray();
            if (available.Length == 0) return true;
            var index = Array.IndexOf(available, command);
            var step = modifiers == ModifierKeys.Shift ? -1 : 1;
            FocusCommand(available[(index + step + available.Length) % available.Length]);
        }
        else if (e.IsRepeat && e.Key is Key.Enter or Key.Space) e.Handled = true;
        return true;
    }

    private void PasteFromEnter(ModifierKeys modifiers, bool repeat)
    {
        if (repeat || _selected is not { } card) return;
        if (modifiers == ModifierKeys.None) PasteEntry(card);
        else if (modifiers == ModifierKeys.Control)
        {
            if (card.Kind == EntryKind.Text) PasteEntry(card, plain: true);
            else if (_undoPending is null) ShowFeedback("Ctrl+Enter 只适用于文字条目");
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_edgeCollapsed)
        {
            e.Handled = true;
            return;
        }
        if (e.Handled)
        {
            return;
        }

        // 选词优先于粘贴、预览和清空。列表上没有输入光标，仍可按字母执行卡片动作。
        if (_composingSearch || (e.Key == Key.ImeProcessed &&
            (KeyFocus != BarKeyboard.Focus.List || e.ImeProcessedKey is not (>= Key.A and <= Key.Z))))
        {
            return;
        }

        if (e.Key != Key.Escape && (KeyFocus == BarKeyboard.Focus.OtherField || OpenMenu is not null))
        {
            // 输入框和弹层处理自己的键；焦点仍在下层列表/搜索框时不让字符漏到下面。
            if (KeyFocus != BarKeyboard.Focus.OtherField && (Cards.IsKeyboardFocusWithin
                || PinnedList.IsKeyboardFocusWithin || SearchBox.IsKeyboardFocusWithin))
            {
                e.Handled = true;
            }
            return;
        }

        if (RouteCommandKey(e)) return;
        if (e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            SetKeyHints(true);
            return;
        }

        // 中文 IME 打开时，字母键以 Key.ImeProcessed 报达（真实键在
        // ImeProcessedKey 里）——键位模型认"用户按了哪个键"，不认输入法
        // 替他转的这一手。票 24 在管理窗（LibraryKeys）做了同一归一，代码
        // 里留了指给窄条的档；这里是那一笔的兑现：字母动作在中文输入法
        // 下也得活着。
        // 带 Alt 的组合走 WM_SYSKEYDOWN：e.Key 报 Key.System，真实键在
        // SystemKey——不归一，Alt+S（只看收藏）这类 Alt 动作永远匹配不上
        // （用户实录 2026-10-05"按 Alt+S 没反应"）。
        var key = e.Key switch
        {
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.System => e.SystemKey,
            _ => e.Key,
        };

        // 长按 D 原来会逐条删除，P / S 会反复切换状态。只拦动作，搜索框仍允许连续输入。
        if (e.IsRepeat && ((key is Key.D or Key.P or Key.S or Key.N or Key.G or Key.O && LetterActs())
            || (key == Key.S && Keyboard.Modifiers == ModifierKeys.Alt)))
        {
            e.Handled = true;
            return;
        }

        // 防抖还没到点就按 Enter / ↑↓ / Ctrl+动作时，不能用上一轮查询的结果。
        if (_searchDebounce.IsEnabled && (key is Key.Enter or Key.Up or Key.Down ||
            (Keyboard.Modifiers == ModifierKeys.Control && key != Key.F)))
        {
            ApplyFilter();
        }

        switch (key)
        {
            case Key.Escape:
                e.Handled = true;

                // The menu peels off first: closing it must not cost the user
                // their place — the bar stays, the selection stays.
                if (_cardMenu is { IsOpen: true } || _cardSubMenu is { IsOpen: true })
                {
                    CloseCardMenu();
                    return;
                }

                // 筛选、标签、归组和更多菜单都是独立的一层；不要隔着弹窗清搜索或关闭窄条。
                if (OpenMenu is { } menu)
                {
                    menu.IsOpen = false;
                    return;
                }

                StepEscape();
                break;

            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                e.Handled = true;
                FocusSearch();
                break;

            // 钉住预览（用户需求 2026-10-28）：搜、挑两种状态都认；规则见 PinPreviewFromKey。
            case Key.T when Keyboard.Modifiers == ModifierKeys.Control && KeyFocus != BarKeyboard.Focus.OtherField:
                e.Handled = true;
                if (!e.IsRepeat) PinPreviewFromKey();
                break;

            // Tab trades focus navigation for filter cycling: Ctrl+F is the
            // way back to the search box, so nothing is lost.
            case Key.Tab:
                e.Handled = true;
                CycleTag(+1);
                break;

            // ←→ cycle kinds. The old !IsTyping guard never fired where it
            // mattered: summon aims the search box, so the box holds focus
            // with an EMPTY query and the arrows did nothing at all (user
            // report 2026-10-05). Same shape as Space below: an empty query
            // hands the key to the window, mid-query it stays with the caret.
            case Key.Left when BarKeyboard.NavigationActs(KeyFocus, HasQuery):
                e.Handled = true;
                CycleKind(-1);
                break;

            case Key.Right when BarKeyboard.NavigationActs(KeyFocus, HasQuery):
                e.Handled = true;
                CycleKind(+1);
                break;

            // ↑↓ walk the list even while the search box holds focus (it
            // does by design, right after summon) and mid-query: a
            // single-line box has no caret rows of its own. The old guard
            // existed only to keep the tag ComboBox's own arrows — that
            // control is gone (U-04), so the guard went with it.
            // 搜索框空着时按 ↑↓ 是在挑卡片，不是在搜：转进「挑」，字母从此是卡片动作。
            case Key.Up or Key.Down when KeyFocus != BarKeyboard.Focus.OtherField:
                e.Handled = true;
                if (BarKeyboard.ArrowStartsPicking(KeyFocus, HasQuery))
                {
                    StartPicking();
                }

                Move(key == Key.Up ? -1 : +1);
                break;

            // Held Space previews the active card in full (ticket 17). The
            // search box is focused right after summoning, so the rule has to
            // tell an empty box from a query being typed: with nothing typed,
            // Space is free to mean "show me"; mid-query it stays a space.
            case Key.Space when Keyboard.Modifiers == ModifierKeys.None
                && BarKeyboard.NavigationActs(KeyFocus, HasQuery):
                e.Handled = true;

                // 按住不放时键盘每 30 毫秒自动重复一次：那不是新的意图，只吞掉（用户实录
                // 2026-10-09：预览图片会抖动——每次重复都把面板重灌了一遍）。
                if (!e.IsRepeat && _selected is { } card)
                {
                    RunPreviewCommand(_previewPolicy.SpaceDown(card.Id));
                }
                break;

            case Key.Enter:
                e.Handled = true;
                PasteFromEnter(Keyboard.Modifiers, e.IsRepeat);
                break;

            case Key.D1 or Key.NumPad1: NumberedRow(1, e); break;
            case Key.D2 or Key.NumPad2: NumberedRow(2, e); break;
            case Key.D3 or Key.NumPad3: NumberedRow(3, e); break;
            case Key.D4 or Key.NumPad4: NumberedRow(4, e); break;
            case Key.D5 or Key.NumPad5: NumberedRow(5, e); break;
            case Key.D6 or Key.NumPad6: NumberedRow(6, e); break;
            case Key.D7 or Key.NumPad7: NumberedRow(7, e); break;
            case Key.D8 or Key.NumPad8: NumberedRow(8, e); break;
            case Key.D9 or Key.NumPad9: NumberedRow(9, e); break;
            case Key.D0 or Key.NumPad0: NumberedRow(10, e); break;

            // 卡片动作字母：挑的时候单按即动作，搜的时候按 Ctrl+字母（规则见 BarKeyboard.LetterActs）。
            case Key.C when LetterActs(isCopy: true):
                e.Handled = true;
                if (_selected is { } copy) ExecuteAction("copy", copy, feedback: null);
                break;

            case Key.O when LetterActs():
                e.Handled = true;
                if (_selected is { } open) ExecuteAction("open", open, feedback: null);
                break;

            case Key.P when LetterActs():
                e.Handled = true;
                if (_selected is { } pin) ExecuteAction("pin", pin, feedback: null);
                break;

            // Alt+S 只看收藏（ADR-0012 #10）：与托盘"收藏当前卡"的 S 分工，
            // 修饰键令它对搜索框里的打字无害。键帽为 FavoriteKeyBadge。
            case Key.S when Keyboard.Modifiers == ModifierKeys.Alt:
                e.Handled = true;
                FavoriteOnly.IsChecked = FavoriteOnly.IsChecked != true;
                break;

            case Key.S when LetterActs():
                e.Handled = true;
                if (_selected is { } favourite) ExecuteAction("favorite", favourite, feedback: null);
                break;

            case Key.N when LetterActs():
                e.Handled = true;
                if (_selected is { } note) ExecuteAction("note", note, feedback: null);
                break;

            case Key.G when LetterActs():
                e.Handled = true;
                if (_selected is { } group) ExecuteAction("group", group, feedback: null);
                break;

            case Key.D when LetterActs():
                e.Handled = true;
                if (_selected is { } del) ExecuteAction("delete", del, feedback: null);
                break;

            // The undo window is narrow on purpose: it answers only while the
            // footer is still showing the deletion it would reverse. 页脚的撤销钮写着 Ctrl+Z：
            // 搜的时候 Ctrl+Z 也认（没有待撤销的删除时，它照常撤销搜索框里的输入）。
            case Key.Z when LetterActs() && _undoPending is not null:
                e.Handled = true;
                RestoreUndo();
                break;

            // 挑的时候按退格：回到搜索框，删掉最后一个字。
            case Key.Back when KeyFocus == BarKeyboard.Focus.List && Keyboard.Modifiers == ModifierKeys.None:
                e.Handled = true;
                ResumeSearch();
                if (HasQuery)
                {
                    SearchBox.Text = SearchBox.Text[..^1];
                    SearchBox.CaretIndex = SearchBox.Text.Length;
                }

                break;
        }

        // 挑的时候按下会出字的键（不是卡片动作的字母、标点、中文输入法打的字）：回去接着搜。焦点在
        // 按下这一刻交还搜索框，随后到来的字符消息就落进搜索框，这个字不会丢。
        if (!e.Handled && KeyFocus == BarKeyboard.Focus.List && TypesText(key))
        {
            ResumeSearch();
        }
    }

    private void NumberedRow(int oneBased, KeyEventArgs e)
    {
        if (!UseRowNumber(Keyboard.Modifiers))
        {
            return;
        }

        if (oneBased <= _pinned.Count + _cards.Count)
        {
            e.Handled = true;
            if (!e.IsRepeat) PasteEntry(RowAt(oneBased - 1));
        }
    }

    private BarKeyboard.EscapeAction NextBarEscape()
        => BarKeyboard.NextEscape(TemporaryPreviewOpen, HasQuery, _subtypeIndex != 0,
            _selectedTag != AnyTag, _kindIndex != 0, FavoriteOnly.IsChecked == true, _selectedGroup is not null);

    private void StepEscape()
    {
        switch (NextBarEscape())
        {
            case BarKeyboard.EscapeAction.ClosePreview:
                // The panel's level in the stack, ready since the keyboard
                // model was written; this is its wiring.
                RunPreviewCommand(_previewPolicy.Escape());
                break;

            case BarKeyboard.EscapeAction.ClearQuery:
                SearchBox.Clear();
                // 显式退出查询不是连续输入；现在就恢复列表，避免点到旧结果。
                ApplyFilter();
                break;

            case BarKeyboard.EscapeAction.ClearSubtypeFilter:
                SetSubtype(0);
                ApplyFilter();
                break;

            case BarKeyboard.EscapeAction.ClearTagFilter:
                SetTag(AnyTag);
                ApplyFilter();
                break;

            case BarKeyboard.EscapeAction.ClearTypeFilter:
                SetKindIndex(0);
                ApplyFilter();
                break;

            case BarKeyboard.EscapeAction.ClearFavoriteFilter:
                FavoriteOnly.IsChecked = false;
                break;

            case BarKeyboard.EscapeAction.ClearGroupFilter:
                SelectGroup(null);
                break;

            case BarKeyboard.EscapeAction.HideWindow:
                Dismiss();
                break;
        }
    }

    private void CycleKind(int delta)
    {
        SetKindIndex(BarKeyboard.Cycle(_kindIndex, delta, _kindChips.Length));
        ApplyFilter();
    }

    private void CycleTag(int delta)
    {
        var index = _tagChoices.IndexOf(_selectedTag);
        SetTag(_tagChoices[BarKeyboard.Cycle(index < 0 ? 0 : index, delta, _tagChoices.Count)]);
        ApplyFilter();
    }
}
