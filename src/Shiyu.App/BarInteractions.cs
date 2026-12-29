using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

internal partial class BarWindow
{
    // --- card context menu ----------------------------------------------------

    private Popup? _cardMenu;

    private Popup? _cardSubMenu;

    /// <summary>
    /// The right-click menu is a Popup the app renders itself, not a system
    /// ContextMenu: a system menu takes focus, and a bar that never activates
    /// can find itself hidden once the menu closes — the user's action would
    /// die half-done. A Popup never activates anything.
    /// </summary>
    private void OnCardRightClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not BarCard card)
        {
            return;
        }

        e.Handled = true;
        Select(card);
        CloseCardMenu();
        OpenCardMenu(card, (FrameworkElement)sender, e.GetPosition((IInputElement)sender));
    }

    private void OpenCardMenu(BarCard card, FrameworkElement anchor, Point at)
    {
        var panel = new StackPanel { MinWidth = 172 };

        if (card.Kind == EntryKind.Text)
        {
            panel.Children.Add(MenuRow("编辑与解释…", string.Empty, false, () =>
            {
                CloseCardMenu();
                App.EditResult(card.Text, card.SourceApp, card.Expression?.SourceApp);
            }));
            if (card.Expression is { } pair)
            {
                panel.Children.Add(MenuRow("复制表达原文", string.Empty, false, () =>
                {
                    CloseCardMenu();
                    var book = new ExpressionBook(_store, () => _settings.BuildExclusionPolicy(), TimeProvider.System);
                    if (!VisibleRows.Contains(card) || !book.CanUse(card.Id, card.Text, pair))
                    {
                        ShowFeedback("表达已变化或命中排除规则，未复制");
                        return;
                    }
                    ShowFeedback(_clipboard.SetText(pair.Original) ? "已复制原文" : "复制失败");
                }));
            }
        }

        foreach (var action in ActionsFor(card))
        {
            // 归组 opens its own submenu here — the tray button opens the
            // chooser popup instead; a menu is where a submenu belongs.
            if (action == "group")
            {
                panel.Children.Add(GroupSubmenuItem(card));
                continue;
            }

            var captured = action;
            panel.Children.Add(MenuRow(
                HoverActions.Name(action),
                ShortcutFor(action),
                HoverActions.IsDestructive(captured),
                () =>
                {
                    CloseCardMenu();
                    ExecuteAction(captured, card, feedback: null);
                }));
        }

        _cardMenu = new Popup
        {
            Child = ScrollableChoices(panel),
            PlacementTarget = anchor,
            Placement = PlacementMode.RelativePoint,
            PlacementRectangle = new Rect(at.X, at.Y, 0, 0),
            StaysOpen = false,
            AllowsTransparency = true,
        };
        _cardMenu.Opened += (_, _) => FlipIntoWorkArea(_cardMenu);
        _cardMenu.IsOpen = true;
    }

    private void CloseCardMenu()
    {
        if (_cardSubMenu is not null)
        {
            _cardSubMenu.IsOpen = false;
            _cardSubMenu = null;
        }

        if (_cardMenu is not null)
        {
            _cardMenu.IsOpen = false;
            _cardMenu = null;
        }
    }

    /// <summary>
    /// What the menu shows next to an action: the key that runs it. The whole
    /// column renders from KeyMap（键位即数据，§5.2）——贴（Enter）与字母行
    /// 同一张表，改表即改菜单列。
    /// </summary>
    private static string ShortcutFor(string action)
        => KeyMap.HintKey(action, KeySurface.Bar) ?? string.Empty;

    private UIElement MenuRow(string label, string shortcut, bool danger, Action run)
    {
        var name = new TextBlock { Text = label };
        if (danger)
        {
            name.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");
        }

        var key = new TextBlock { Text = shortcut, MinWidth = 26, Margin = new Thickness(8, 0, 0, 0), TextAlignment = TextAlignment.Right };
        key.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
        DockPanel.SetDock(key, Dock.Right);

        var content = new DockPanel();
        content.Children.Add(key);
        content.Children.Add(name);

        var row = BarMenuButton(content, label);
        if (shortcut.Length > 0) System.Windows.Automation.AutomationProperties.SetAcceleratorKey(row, shortcut);
        row.Click += (_, _) => run();
        return row;
    }

    // 与历史和模板菜单共用整行悬停、焦点环和点击区域，避免每一行再套一圈按钮边框。
    private static Button BarMenuButton(object content, string name)
    {
        var button = new Button { Content = content };
        button.SetResourceReference(StyleProperty, "MenuRowButton");
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    private static Button MenuChoice(string label, bool selected)
    {
        var mark = new TextBlock { Width = 22, Text = selected ? "✓" : string.Empty };
        mark.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
        var content = new DockPanel();
        content.Children.Add(mark);
        content.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis });
        var row = BarMenuButton(content, selected ? $"{label}，已选中" : label);
        row.ToolTip = label;
        return row;
    }

    /// <summary>The one second-level menu: filing the card into a group.</summary>
    private UIElement GroupSubmenuItem(BarCard card)
    {
        var label = new TextBlock { Text = HoverActions.Name("group") };
        var shortcut = ShortcutFor("group");
        var arrow = new TextBlock { Text = $"{shortcut}  ▸", MinWidth = 26, TextAlignment = TextAlignment.Right };
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");
        DockPanel.SetDock(arrow, Dock.Right);

        var content = new DockPanel();
        content.Children.Add(arrow);
        content.Children.Add(label);

        var row = BarMenuButton(content, label.Text);
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(row, shortcut);

        row.MouseEnter += (_, _) =>
        {
            if (_cardSubMenu is not null)
            {
                _cardSubMenu.IsOpen = false;
            }

            var list = new StackPanel { MinWidth = 140 };
            foreach (var group in _store.Groups())
            {
                var captured = group;
                var item = BarMenuButton($"{group.Icon ?? "组"} {group.Name}", group.Name);
                item.Click += (_, _) =>
                {
                    CloseCardMenu();
                    FileCardInto(card, captured.Id);
                };
                list.Children.Add(item);
            }

            var ungrouped = BarMenuButton("未分组", "未分组");
            ungrouped.Click += (_, _) =>
            {
                CloseCardMenu();
                FileCardInto(card, null);
            };
            list.Children.Add(ungrouped);

            var manage = BarMenuButton("管理分组…", "管理分组");
            manage.Click += (_, _) =>
            {
                CloseCardMenu();
                OnManageGroups(this, new RoutedEventArgs());
            };
            list.Children.Add(manage);

            _cardSubMenu = new Popup
            {
                Child = ScrollableChoices(list),
                PlacementTarget = row,
                Placement = PlacementMode.Right,
                StaysOpen = false,
                AllowsTransparency = true,
            };
            _cardSubMenu.IsOpen = true;
        };

        return row;
    }

    internal static Border ScrollableChoices(StackPanel items)
        => MenuSurface(new ScrollViewer
        {
            Content = items,
            MaxHeight = 360,
            MaxWidth = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        });

    internal static Border MenuSurface(FrameworkElement panel)
    {
        // The WithPopupFont wrapper carries the font: a popup lives in its own
        // HWND with no property inheritance from the bar, and its text would
        // otherwise fall back to the 12px system font.
        var border = new Border
        {
            Child = WithPopupFont(panel),
            Padding = new Thickness(4),
        };
        // 弹层外壳的圆角走 Radius.Overlay（UI 报告 §4.3：菜单/下拉/弹层 8）。
        border.SetResourceReference(Border.CornerRadiusProperty, "Radius.Overlay");
        border.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        border.BorderThickness = new Thickness(1);
        return border;
    }

    /// <summary>
    /// A popup lives in its own HWND with no property inheritance from the
    /// bar — its text would fall back to the 12px system font. Neither Popup
    /// nor Border nor StackPanel is a Control, so the font rides on a
    /// ContentControl wrapper, which every child inherits from.
    /// </summary>
    internal static ContentControl WithPopupFont(FrameworkElement content)
    {
        return new ContentControl
        {
            Content = content,
            FontFamily = PopupFont,
            FontSize = PopupText,
        };
    }

    /// <summary>The popup font stack (tokens), shared by every self-built menu.</summary>
    private static FontFamily PopupFont
        => (FontFamily)Application.Current.FindResource("Font.Ui");

    private static double PopupText
        => (double)Application.Current.FindResource("Type.Body");

    /// <summary>
    /// A menu that would hang off the screen edge is nudged back in — measured
    /// in physical pixels against the work area of the monitor it is on, and
    /// shifted in device-independent units.
    /// </summary>
    internal static void FlipIntoWorkArea(Popup popup)
    {
        if (popup.Child is not FrameworkElement content
            || PresentationSource.FromVisual(content) is not { } source
            || source.CompositionTarget is not { } transform)
        {
            return;
        }

        var scale = transform.TransformToDevice;
        var topLeft = content.PointToScreen(new Point(0, 0));
        // 锚点归属的屏幕才是目标；菜单左上角可能已经越过任务栏或相邻屏。
        var anchor = popup.PlacementTarget is FrameworkElement { IsVisible: true } target
            ? target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2))
            : topLeft;
        var work = ScreenGeometry.WorkAreaAt(new ScreenPoint((int)Math.Floor(anchor.X), (int)Math.Floor(anchor.Y)));
        var monitor = new MonitorLayout(work, scale.M11, scale.M22);
        var (dx, dy) = monitor.PopupDelta(topLeft.X, topLeft.Y, content.ActualWidth, content.ActualHeight);
        if (dx != 0) popup.HorizontalOffset += dx;
        if (dy != 0) popup.VerticalOffset += dy;
    }

    // --- interaction ---------------------------------------------------------

    private void OnCardPressed(object sender, MouseButtonEventArgs e)
    {
        // Handled, so the press does not turn into a window drag.
        e.Handled = true;

        // The press origin arms the drag: only movement beyond the system's
        // minimum distance is a carry, everything shorter stays a click.
        _dragOrigin = e.GetPosition(null);

        if (((FrameworkElement)sender).DataContext is not BarCard card)
        {
            return;
        }

        // Ctrl-click on a link or email opens it — the same modifier whose
        // hints dress it as clickable, so the affordance and the act agree.
        if (card.IsOpenable && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            OpenUri(card);
            return;
        }

        Select(card);

        // 点卡片就是在挑：焦点交给列表，接着按的字母是这张卡的动作，不再打进搜索框（用户实录 2026-10-22）。
        StartPicking();

        // Border is not a Control and has no double-click of its own; the
        // count on the press is the same information.
        if (e.ClickCount == 2)
        {
            // 双击 = 粘贴（ADR-0012 #9）：窄条只有这一个"挑来用"的动词
            // （票 26 合并后快速粘贴同扇窗、同动词）；复制交给托盘的
            // C 钮与 C 键。
            PasteEntry(card);
        }
    }

    /// <summary>
    /// Any card dragged with the left button carries what it is out to
    /// wherever the user drops it — text (with formatting and a plain
    /// fallback), images as pictures, files as files. Dead paths stay behind:
    /// a drag that silently produces nothing is worse than one that visibly
    /// carries less, and an all-dead card says so through a toast.
    /// </summary>

    // Where the current button press began, so a jitter during a click never
    // turns into a drag: the system's own minimum drag distance decides.
    private Point? _dragOrigin;

    /// <summary>
    /// The thumbnail for a card whose background decode has not landed —
    /// fetched here, once, for a drag that would otherwise carry nothing
    /// (O-36's one synchronous exception: the user is holding the mouse
    /// button down, asking for this specific entry).
    /// </summary>
    private System.Windows.Media.Imaging.BitmapSource? DecodeThumbnailNow(long id)
    {
        var payload = _store.BlobsOf([id]).GetValueOrDefault(id);
        var decoded = AppIconCache.Decode(payload?.ThumbnailPng, 0);

        if (decoded is not null)
        {
            // What the drag carries, later cards show too — unless the card
            // already holds its sharp original.
            var card = _cards.FirstOrDefault(c => c.Id == id)
                ?? _pinned.FirstOrDefault(c => c.Id == id);

            if (card is not null && !card.IsSharp)
            {
                card.Thumbnail = decoded;
            }
        }

        // AppIconCache.Decode builds BitmapImages; the narrower return type
        // keeps drag-out callers honest without a cast at every use.
        return decoded as System.Windows.Media.Imaging.BitmapSource;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragOrigin = null;
            return;
        }

        if (_dragOrigin is not { } origin)
        {
            return;
        }

        var here = e.GetPosition(null);
        if (Math.Abs(here.X - origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(here.Y - origin.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        // One drag attempt per press: repeated moves must not re-enter the
        // modal loop the moment it closes.
        _dragOrigin = null;

        if (((FrameworkElement)sender).DataContext is not BarCard card)
        {
            return;
        }

        // A drag begins on movement with the button held — the user's intent
        // to carry, not to click. Everything the entry is rides along: text
        // with its formatting and a plain fallback, images as pictures,
        // files as files.
        var data = new DataObject();
        switch (card.Kind)
        {
            case EntryKind.Text:
                data.SetText(card.Text, TextDataFormat.UnicodeText);

                // Rich destinations get the RTF form; plain ones quietly use
                // the text above — one payload, both worlds. (HTML is left
                // out: WPF writes it header-less and targets mangle it.) The
                // formats are fetched here, at the moment of the drag: listed
                // cards are narrow by design (O-22).
                if (_store.Get(card.Id) is { Rtf: { Length: > 0 } rtf })
                {
                    data.SetText(rtf, TextDataFormat.Rtf);
                }

                break;

            case EntryKind.Image:
                // 拖出优先给原图（保留期内的存档文件）；原图被清理了才退到
                // 缩略图——320px 的缩略图拖进编辑器是半张图。附带文件格式
                // 让资源管理器/文件夹也能接（位图格式它们不收）。
                // 不再附带文本：图片条目的 Text 是「图片 W×H」这类标签串，
                // 落进搜索框就是一行废话（用户实录 2026-10-05）。
                BitmapSource? picture = null;
                string? originalFile = null;
                if (_store.Get(card.Id) is { } imageEntry
                    && imageEntry.OriginalPath is { Length: > 0 } path
                    && File.Exists(path))
                {
                    originalFile = path;
                    picture = LoadImageFile(path);
                }

                picture ??= (card.Thumbnail as BitmapSource) ?? DecodeThumbnailNow(card.Id);
                if (picture is null)
                {
                    return;
                }

                data.SetImage(picture);
                if (originalFile is not null)
                {
                    var drop = new System.Collections.Specialized.StringCollection();
                    drop.Add(originalFile);
                    data.SetFileDropList(drop);
                }

                break;

            default:
                var alive = DraggedFiles(card.Files);
                if (alive.Count == 0)
                {
                    // Every path gone: a drag that silently produces nothing
                    // reads as breakage. One quiet toast says why not.
                    DeadDragNotice?.Invoke("原文件已不存在，无法拖出。");
                    return;
                }

                var dropList = new System.Collections.Specialized.StringCollection();
                dropList.AddRange([.. alive]);
                data.SetFileDropList(dropList);
                break;
        }

        DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Copy);
    }

    /// <summary>Sent upward so the tray can say what the card cannot.</summary>
    public event Action<string>? DeadDragNotice;

    /// <summary>拖出时留下的仍存在的路径：文件与目录都算（appa01-F003）。</summary>
    internal static IReadOnlyList<string> DraggedFiles(IReadOnlyList<string> paths)
        => paths.Where(FileEntries.Alive).ToList();

    /// <summary>
    /// The archived original, decoded at full size for a drag-out. OnLoad +
    /// freeze so the payload never keeps the file open past the drop.
    /// </summary>
    private static BitmapSource? LoadImageFile(string path)
    {
        try
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            // expected: 原图文件在存在性检查与解码之间被保留清理删掉——
            // 拖出退回缩略图，不为一条正在过期的记录崩窗口。
            return null;
        }
    }

    private void OpenUri(BarCard card)
        => OpenUrl(card.Subtype == EntrySubtype.Email
            ? "mailto:" + card.Text.Trim()
            : card.Text.Trim());

    /// <summary>打开即弃（O-43）：.NET 9 的 Process 是 IDisposable，弃置不写
    /// 句柄要等到终结器——浏览器自己会活。钉住预览的动作行走同一条路。</summary>
    private void OpenUrl(string url)
    {
        try
        {
            using var opened = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception failure)
        {
            // 用户点名要打开的东西没动静就是坏掉的样（O-24）：托盘说一句，
            // 日志留一条，窗口不碎。
            Log.Event(LogEvent.OpenLinkFailed, failure);
            DeadDragNotice?.Invoke("没能打开链接或邮箱地址。");
        }
    }

    // --- hover actions --------------------------------------------------------

    /// <summary>Which of the user's chosen actions this card can honour, in their order.</summary>
    public IReadOnlyList<string> ActionsFor(BarCard card)
        => HoverActions.AvailableFor(
            HoverActions.Sanitise(_settings.BarActions), card.Kind, card.HasOriginal,
            card.IsProtected);

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        // The preview hears about the card even when the tray visuals are not
        // reachable: policy first, presentation second.
        if (((FrameworkElement)sender).DataContext is BarCard entered)
        {
            RunPreviewCommand(_previewPolicy.HoverEnter(entered.Id));
        }

        if (Tree.FindDescendant<ActionTray>((DependencyObject)sender) is not { } tray
            || Tree.FindDescendant<HandoverText>((DependencyObject)sender) is not { } handover)
        {
            return;
        }

        handover.Yield();
        tray.Open();

        // Hover reveals the original behind a note: the note is the face the
        // user wrote, the content is what they come back for.
        if (((FrameworkElement)sender).DataContext is BarCard { Note.Length: > 0 } noted)
        {
            ApplyFace(noted, hovered: true);
        }
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is BarCard)
        {
            RunPreviewCommand(_previewPolicy.HoverLeave());
        }

        if (Tree.FindDescendant<ActionTray>((DependencyObject)sender) is not { } tray
            || Tree.FindDescendant<HandoverText>((DependencyObject)sender) is not { } handover)
        {
            return;
        }

        tray.Close();
        handover.Return();

        if (((FrameworkElement)sender).DataContext is BarCard { Note.Length: > 0 } noted)
        {
            ApplyFace(noted, hovered: false);
        }
    }

    /// <summary>Runs one hover action. Invoked from any card's tray via the container's subscription.</summary>
    public void RunHoverAction(string id, BarCard card, Button button)
        => ExecuteAction(id, card, button);

    /// <summary>
    /// The tray's ⋯（§6.1）：the folded low-frequency pair — 打开/定位 —
    /// listed in a popup beside the button that collected them. The window
    /// owns the chrome; the tray only knows where it sits.
    /// </summary>
    private Popup? _trayMorePopup;

    public void OpenTrayMore(BarCard card, IReadOnlyList<string> folded, Button anchor)
    {
        if (_trayMorePopup is { IsOpen: true })
        {
            _trayMorePopup.IsOpen = false;
            return;
        }

        var host = new StackPanel { MinWidth = 120 };

        foreach (var action in folded)
        {
            var captured = action;
            host.Children.Add(MenuRow(
                HoverActions.Name(action),
                ShortcutFor(action),
                HoverActions.IsDestructive(captured),
                () =>
                {
                    _trayMorePopup!.IsOpen = false;
                    ExecuteAction(captured, card, feedback: null);
                }));
        }

        _trayMorePopup = new Popup
        {
            Child = WithPopupFont(MenuSurface(host)),
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
        };
        _trayMorePopup.Opened += (_, _) => FlipIntoWorkArea(_trayMorePopup);
        _trayMorePopup.IsOpen = true;
    }

    /// <summary>
    /// Executes one action. The keyboard uses this too, where there is no
    /// button to give feedback on.
    /// </summary>
    private void ExecuteAction(string id, BarCard card, Button? feedback)
    {
        // A real action is the strongest "user has found it" signal: the
        // teaching row steps aside and the counter ticks toward never-again.
        if (_hintShowing)
        {
            DismissFirstUseHint();
        }

        _firstUseHints.RegisterAction();

        // L2 适时教学（§5.2）：只数鼠标路径（feedback 带按钮即鼠标触发）；
        // 第 3 次且从未提示过时拿到那句话，随动作自己的反馈一行说出。
        _pendingKeyHint = feedback is not null ? _mouseKeyHints.Note(id) : null;

        switch (id)
        {
            case "copy":
                var sequence = _capture.ClipboardSequence;
                if (VisibleRows.Contains(card) && _store.Get(card.Id) is { } payload && payload.Text == card.Text
                    && payload.Expression == card.Expression && WriteCard(payload, sequence))
                {
                    SelfWrite(() => _store.BumpUse(card.Id));
                    Confirm(feedback, true);
                    ShowFeedback("已复制");
                }
                else
                {
                    Confirm(feedback, false);
                }
                break;

            case "plain":
                if (card.Kind == EntryKind.Text) PasteEntry(card, plain: true);
                break;

            case "ocr":
                // 图里的字（评审 2026-10-16 F-07）：认与读都在后台，回来再说结果。
                var beforeOcr = _capture.ClipboardSequence;
                _ = CopyImageTextAsync(card, feedback, text => _clipboard.SetText(text, beforeOcr));
                break;

            case "paste":
                PasteEntry(card);
                break;

            case "open":
                OpenOriginal(card);
                break;

            case "locate":
                LocateOriginal(card);
                break;

            case "pin":
                SelfWrite(() => _store.SetPinned(card.Id, !card.IsPinned));
                ReloadData();

                // 搜的时候按 Ctrl+P 也一样：选中跟着这张卡去置顶区（或回到原处），再按一次就是取消。
                SelectId(card.Id);
                break;

            case "favorite":
                SelfWrite(() => _store.SetFavorite(card.Id, !card.Favorite));

                // In place: a favourite joins a collection and never moves,
                // so the list around it must not so much as blink.
                card.Favorite = !card.Favorite;
                if (!card.Favorite && FavoriteOnly.IsChecked == true)
                {
                    ReloadData();
                }
                else
                {
                    _browser.RefreshMarkers(card.Id);
                }
                break;

            case "note":
                EditNote(card);
                break;

            case "group":
                OpenGroupChooser(card, feedback);
                break;

            case "delete":
                // The keyboard path has no tray to hide; the guard answers
                // for it what the hidden button answers for the mouse.
                if (card.IsProtected || !VisibleRows.Contains(card))
                {
                    _pendingKeyHint = null;
                    return;
                }

                // 删除会强制关闭该条目的所有预览；撤销只能恢复库里的原文，不能恢复编辑框。
                if ((_preview is { HasEditedText: true } current && current.CardId == card.Id)
                    || _pinnedPreviews.Any(window => window.CardId == card.Id && window.HasEditedText))
                {
                    _pendingKeyHint = null;
                    ShowFeedback("这条记录的预览有未保存的修改，请先保存或关闭预览。");
                    return;
                }

                // Snapshot before the delete: the undo re-inserts the whole
                // row — content, tags, group, note, pin — under a new id.
                var snapshot = _store.Get(card.Id);
                var groupName = snapshot is null ? null : _store.GroupOf(snapshot)?.Name;

                var deleted = false;
                SelfWrite(() => deleted = _store.Delete(card.Id,
                    keepFavorites: _settings.ProtectEntries && _settings.ProtectFavorites,
                    keepPinned: _settings.ProtectEntries && _settings.ProtectPinned));
                if (!deleted)
                {
                    ReloadData();
                    ShowFeedback("条目已被保护或已移除，未执行删除");
                    return;
                }
                _browser.Forget(card.Id);
                RemoveCard(card);
                UpdateFooter();
                EnsureActiveItem();

                if (snapshot is not null)
                {
                    ShowFeedback($"已删除「{TruncateFeedback(snapshot)}」",
                        [(snapshot, groupName)]);
                }
                break;
        }

        // 动作没有自己的反馈行时（置顶/收藏就地改卡），提示条自己占一行；
        // 已经随反馈说过的（ShowFeedback 消费掉），这里自然为空。
        if (_pendingKeyHint is { } hint)
        {
            ShowFeedback(hint);
        }
    }

    private long _ocrRequest;

    /// <summary>只有最近一次请求可以复制。识别仍可入库，但收窗、筛掉或新复制后不再写剪贴板。</summary>
    private async Task CopyImageTextAsync(BarCard card, Button? feedback, Func<string, bool> write)
    {
        var request = ++_ocrRequest;
        OcrRead result;
        try
        {
            var read = OcrTextOf?.Invoke(card.Id);
            if (read is { IsCompleted: false }) ShowFeedback("正在识别图中文字…");
            result = read is null ? new(null, "文字识别不可用") : await read;
        }
        catch (Exception failure)
        {
            // expected: 识别是锦上添花；图坏了只说一句，留一行日志。
            Log.Event(LogEvent.OcrFailed, failure, ("bar", 1));
            result = new(null, "无法读取原图，请稍后重试");
        }

        if (request != _ocrRequest || !IsVisible || _edgeCollapsed || !VisibleRows.Contains(card))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(result.Text))
        {
            Confirm(feedback, false);
            ShowFeedback(result.Problem ?? "图上没有认出文字");
            return;
        }

        bool copied;
        try
        {
            copied = write(result.Text);
        }
        catch (InvalidOperationException failure)
        {
            Log.Event(LogEvent.OcrFailed, failure, ("clipboard", 1));
            copied = false;
        }

        if (!copied)
        {
            Confirm(feedback, false);
            ShowFeedback("剪贴板已更改或被占用，未复制");
            return;
        }

        SelfWrite(() => _store.BumpUse(card.Id));
        Confirm(feedback, true);
        ShowFeedback("已复制图中的文字");
    }

    /// <summary>The feedback row is one line: keep a deleted name honest to it.</summary>
    private static string TruncateFeedback(Entry entry)
    {
        var text = entry.Note is { Length: > 0 } note ? note : entry.Text;
        text = text.Split('\n')[0].Trim();
        return text.Length <= 12 ? text : text[..12] + "…";
    }

    /// <summary>
    /// Copies an entry as itself: plain text always, the HTML and RTF forms
    /// when the entry has them, so a rich destination receives the formatting
    /// and a plain one receives readable text. The formats come from the
    /// payload table on the spot — a listed card does not carry them (O-22).
    /// </summary>
    private bool WriteCard(Entry entry, uint expected, bool plain = false)
    {
        // 图片复制图片本身（原图字节，PNG + DIB 双格式）；原图没了返回 false，
        // 由调用方说一声——占位标签「图片 宽×高」贴出去没有任何用处。
        if (entry.Kind == EntryKind.Image)
        {
            var path = entry.OriginalPath;
            if (path is not { Length: > 0 } || !File.Exists(path))
            {
                return false;
            }

            try
            {
                return _clipboard.SetImage(File.ReadAllBytes(path), expected);
            }
            catch (Exception failure)
            {
                // expected: 原图读不出（被占用/损坏）——照失败办，不留假成功。
                Log.Event(LogEvent.OpenLinkFailed, failure, ("copy-image", 1));
                return false;
            }
        }

        if (entry.Kind == EntryKind.Files) return entry.Files.Count > 0 && _clipboard.SetFiles(entry.Files, expected);
        return !plain && entry.Expression is null && (entry.Html is { Length: > 0 } || entry.Rtf is { Length: > 0 })
            ? _clipboard.SetRich(entry.Text, entry.Html, entry.Rtf, expected)
            : _clipboard.SetText(entry.Text, expected);
    }

    /// <summary>
    /// 钉住预览动作行的执行者（用户需求 2026-10-20）：动作名 + 此刻文本 + 条目，
    /// 复用条上现成的实现——打开走 OpenUrl，路径的打开/定位与窄条动作同一条
    /// 解析，存为新条目直接入库（用户亲手改写的草稿，无需再过排除名单）。
    /// 反馈一律走托盘：钉住的预览常常在窄条隐藏时独自工作。
    /// </summary>
    internal void RunWorkbenchAction(string action, long cardId, string text)
    {
        switch (action)
        {
            case "copy":
                if (WorkbenchCopyText(_store.Get(cardId), text) is { } copied)
                {
                    if (_clipboard.SetText(copied))
                    {
                        DeadDragNotice?.Invoke("已复制");
                    }
                }
                break;
            case "open-uri":
                OpenUrl(text);
                break;
            case "open-path":
                var openTarget = WorkbenchPath(_store.Get(cardId), text);
                if (openTarget is null)
                {
                    DeadDragNotice?.Invoke("原路径已不存在。");
                }
                else if (!OpenPath(openTarget, locate: false))
                {
                    DeadDragNotice?.Invoke("没能打开原文件，它可能已被移动或删除。");
                }
                break;
            case "locate-path":
                var locateTarget = WorkbenchPath(_store.Get(cardId), text);
                if (locateTarget is null)
                {
                    DeadDragNotice?.Invoke("原路径已不存在。");
                }
                else if (!OpenPath(locateTarget, locate: true))
                {
                    DeadDragNotice?.Invoke("没能定位原文件的位置。");
                }
                break;
            case "copy-image":
                if (_store.Get(cardId)?.OriginalPath is { Length: > 0 } path && File.Exists(path))
                {
                    _clipboard.SetImage(File.ReadAllBytes(path));
                }
                break;
            case "save-as-new":
                SelfWrite(() => _store.Append(text, "Shiyu", DateTimeOffset.UtcNow));
                DeadDragNotice?.Invoke("已存为新条目");
                break;
        }
    }

    /// <summary>
    /// 工作台「复制」对文件条目复制存储的真实路径（每行一条，与历史详情一致），
    /// 其余条目照旧复制此刻的可见/草稿文本；文件条目的路径为空时返回 null，不写剪贴板。
    /// </summary>
    internal static string? WorkbenchCopyText(Entry? entry, string text)
        => entry switch
        {
            { Kind: EntryKind.Files } files => files.Files.Count == 0
                ? null
                : string.Join(Environment.NewLine, files.Files),
            _ => text,
        };

    /// <summary>
    /// 工作台路径动作的真实目标：文件条目用已存的首个仍存在的路径（目录也算存在），
    /// 文本路径仍用当前草稿（尚未保存的编辑以文字为准）；没有可用目标时返回 null。
    /// </summary>
    internal static string? WorkbenchPath(Entry? entry, string text)
        => entry switch
        {
            { Kind: EntryKind.Files } files => FileEntries.FirstAlive(files.Files),
            _ => FileEntries.Alive(text) ? text : null,
        };

    /// <summary>打开或定位一个已解析路径，复用窄条路径动作的异常处理与释放约定。</summary>
    private static bool OpenPath(string path, bool locate)
    {
        try
        {
            if (locate)
            {
                using var explorer = System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
                return true;
            }

            using var opened = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.OpenLinkFailed, failure, locate ? ("locate", 1) : ("file", 1));
            return false;
        }
    }

    /// <summary>
    /// Pastes into the window the user was in before summoning the bar. The
    /// bar hides first — until it does, it is the thing in the way of the
    /// foreground the paste needs. A rich entry pastes as itself: formats
    /// written first, then the keystroke into the restored window.
    ///
    /// The hide is the full <see cref="Dismiss"/> (O-37): this path once
    /// called Hide directly, which left the preview clock armed and skipped
    /// the lightweight drop — a pasted-from bar kept its decoded thumbnails
    /// and its timers alive for as long as it sat hidden. The reason rides
    /// through to the refresh policy, which keeps that invariant tested.
    ///
    /// 钉住的窄条不收（用户需求 2026-10-10）：只把前台还给用户刚才所在的
    /// 窗口，窄条留在原地、仍在最前。还不回去（那扇窗已经关了）就不发
    /// Ctrl+V——前台还是窄条自己，按下去只会贴进搜索框；那就照「复制」办，
    /// 交给用户自己贴。
    /// </summary>
    private void PasteEntry(BarCard card, bool plain = false) => PasteEntryTo(card, _returnTo, plain);

    private void PasteEntryTo(BarCard card, IPasteTarget target, bool plain)
    {
        var sequence = _capture.ClipboardSequence;
        if (!VisibleRows.Contains(card) || _store.Get(card.Id) is not { } entry
            || card.Text != entry.Text || card.Expression != entry.Expression)
        {
            ShowFeedback("条目已变化，请重新选择");
            return;
        }
        if (entry.Kind == EntryKind.Image && !entry.HasOriginal)
        {
            ShowFeedback("原图已清理或丢失，无法粘贴");
            return;
        }
        if (entry.Kind == EntryKind.Files && (entry.Files.Count == 0 || card.AllPathsDead))
        {
            ShowFeedback("原文件已移动或删除，无法粘贴");
            return;
        }

        if (_settings.BarPinned)
        {
            RunPreviewCommand(_previewPolicy.BarHidden());
        }
        else
        {
            Dismiss(BarHideReason.Pasted);
        }

        var delivery = _capture.PasteTo(target, sequence, expected => WriteCard(entry, expected, plain));
        if (delivery.Copied) SelfWrite(() => _store.BumpUse(card.Id));
        if (delivery.Outcome == PasteOutcome.Pasted)
        {
            if (_settings.BarPinned && Docked)
            {
                _summoned = false;
                DockCollapse();
            }
            Pasted?.Invoke();
            return;
        }

        var notice = delivery.Feedback("到剪贴板");
        if (IsVisible && !_edgeCollapsed && _undoPending is null) ShowFeedback(notice);
        else DeadDragNotice?.Invoke(notice);
    }

    private void OpenOriginal(BarCard card)
    {
        var target = FileEntries.FirstAlive(card.Files)
            ?? (card.OriginalPath is { Length: > 0 } path && FileEntries.Alive(path) ? path : null);

        if (target is null)
        {
            // 解析不到目标（原对象已被移动或删除）也不再一声不吭：点了就要有下文。
            DeadDragNotice?.Invoke("原文件可能已被移动或删除。");
            return;
        }

        try
        {
            // 同 OpenUri：打开即弃（O-43）。
            using var opened = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception failure)
        {
            // 同 OpenUri（O-24）：点了没动静要有说法。文件搬走/失效是清理
            // 后的正常事，托盘一句足矣。
            Log.Event(LogEvent.OpenLinkFailed, failure, ("file", 1));
            DeadDragNotice?.Invoke("没能打开原文件，它可能已被移动或删除。");
        }
    }

    private void LocateOriginal(BarCard card)
    {
        var target = FileEntries.FirstAlive(card.Files)
            ?? (card.OriginalPath is { Length: > 0 } path && FileEntries.Alive(path) ? path : null);

        if (target is null)
        {
            // 解析不到目标（原对象已被移动或删除）也不再一声不吭：点了就要有下文。
            DeadDragNotice?.Invoke("原文件可能已被移动或删除。");
            return;
        }

        try
        {
            using var opened = System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{target}\"");
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.OpenLinkFailed, failure, ("locate", 1));
            DeadDragNotice?.Invoke("没能定位原文件的位置。");
        }
    }

    /// <summary>
    /// The note editor: one box, three exits. Owned by the bar so it stays on
    /// top of it and follows it away.
    /// </summary>
    private void EditNote(BarCard card)
    {
        var editor = new Window
        {
            Title = "备注",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        editor.SetResourceReference(BackgroundProperty, "Brush.Background");
        editor.SetResourceReference(ForegroundProperty, "Brush.Text");

        var box = new TextBox
        {
            Text = card.Note ?? string.Empty,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 110,
            Margin = new Thickness(12),
            Padding = new Thickness(6, 4, 6, 4),
        };
        box.SetResourceReference(Control.BackgroundProperty, "Brush.SurfaceInput");
        box.SetResourceReference(Control.ForegroundProperty, "Brush.Text");

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 12, 12),
        };

        var save = new Button { Content = "保存", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(6, 0, 0, 0) };
        var remove = new Button { Content = "删除备注", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };

        void CommitNote(string? value)
        {
            SelfWrite(() => _store.SetNote(card.Id, value));
            if (!string.IsNullOrWhiteSpace(_browser.Query))
            {
                // 备注本身也参与匹配，改动后可能不再属于当前结果。
                ReloadData();
            }
            else
            {
                _browser.RefreshMarkers(card.Id);
                card.Note = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                ApplyFace(card, hovered: false);
            }
            editor.Close();
        }

        save.Click += (_, _) => CommitNote(box.Text);
        remove.Click += (_, _) => CommitNote(null);
        cancel.Click += (_, _) => editor.Close();

        buttons.Children.Add(cancel);
        buttons.Children.Add(remove);
        buttons.Children.Add(save);

        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        editor.Content = panel;

        box.Focus();
        box.SelectAll();
        editor.ShowDialog();
    }

    /// <summary>
    /// 浏览时以备注作卡面、悬停显示正文。搜索时命中行已说明备注，
    /// 卡面直接显示实际要贴回的文字，避免误把备注当成待粘贴内容。
    /// </summary>
    private static void ApplyFace(BarCard card, bool hovered)
    {
        card.Face = card.Note is { Length: > 0 } && !hovered && card.SearchHits is null ? card.Note : card.Preview;
    }
}
