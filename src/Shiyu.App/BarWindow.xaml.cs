using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// The narrow bar (ticket 12): about 360px wide, no system chrome,
/// topmost, dragged by its background and resized by a grip, summoned at the
/// caret by the quick-paste hotkey — its only entrance since 用户需求
/// 2026-10-10 — and gone after the paste unless pinned (常驻钉住). It serves
/// the dozens-of-times-a-day quick reads; the full library window stays for
/// the weekly tidy and is untouched by this.
///
/// Pinned and regular history have independent recycling viewports. Keyboard
/// shortcuts see one ordered sequence, pins first.
/// </summary>
internal partial class BarWindow : Window
{
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(120);
    private const string AnyTag = "全部";

    private readonly EntryStore _store;
    private readonly AppIconCache _icons;
    private readonly IHistoryClipboard _clipboard;
    private readonly SelectionCapture _capture;
    private readonly FileTypeIcons _fileIcons;

    /// <summary>
    /// The shared file-existence verdicts (O-36): every renderer — cards,
    /// the preview panel — reads this instead of the disk, and background
    /// probes fill it. Shared with the preview window on purpose: a path
    /// probed for a card is a path the preview never has to wait for.
    /// </summary>
    private readonly FileExistenceCache _fileProbe;

    private readonly HistoryBrowser _browser;
    private readonly ObservableCollection<BarCard> _pinned = [];
    private readonly ObservableCollection<BarCard> _cards = [];
    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce;

    // --- preview panel (ticket 17) ------------------------------------------------
    // The policy decides when the preview opens, follows, and closes; this
    // window supplies the events and owns the timers. Time-based decisions
    // each arm one single-shot timer for exactly the pending deadline (O-37),
    // so a bar that is merely visible asks the scheduler for nothing.

    private PreviewWindow? _preview;

    private PreviewPolicy _previewPolicy = new(500, () => Environment.TickCount64);

    /// <summary>
    /// 显隐与刷新的判定（票 16 / O-27 下沉候选 5）：何时重读、何时进轻量、
    /// 一条 Changed 该不该触发刷新，都由这台 Core 状态机裁定；本窗只剩
    /// "把命令应用到窗口"的 <see cref="RunRefresh"/> 一层。
    /// </summary>
    private BarRefreshPolicy _refreshPolicy = new(true);

    private System.Windows.Threading.DispatcherTimer? _previewTick;

    private BarCard? _selected;
    private AppSettings _settings;

    /// <summary>
    /// 贴回哪扇窗。呼出那一刻记一次；钉住的窄条一直开着，用户在别的窗口里
    /// 打了一阵字再回来点卡片，要贴回的是他刚才所在的那扇——点下窄条的那一刻
    /// 再记一次（<see cref="NoteClickActivation"/>）。
    /// </summary>
    private ForegroundWindow _returnTo;

    // --- 贴边隐藏（用户需求 2026-10-20）：常驻钉住的窄条缩进顶缘只露细条，
    //     鼠标进细条展开、离开收回；全屏应用在前台时不展开。只对停在顶缘的
    //     窄条起作用；拖动只改位置，从不改开关（用户需求 2026-10-22）。 ----------
    private bool _edgeCollapsed;
    private bool _compactStrip;
    private bool EdgeDockActive => _settings.BarEdgeDock && _settings.BarPinned;

    /// <summary>贴边真正生效：开关开着，窄条也停在顶缘（收着、滑到一半都算）。</summary>
    private bool Docked => EdgeDockActive && (_edgeCollapsed || RestsAtTopEdge());

    /// <summary>窄条此刻贴边生效——拥有者据此决定打开开关时要不要提示「拖到顶端」。</summary>
    internal bool IsDocked => IsVisible && Docked;

    private bool RestsAtTopEdge()
        => WindowRects.TryGet(new System.Windows.Interop.WindowInteropHelper(this).Handle, out var rect)
            && RestsAtTopEdge(rect);

    /// <summary>顶缘按窗口底边所在屏的工作区算：收起时顶边在屏幕外，按顶边找屏会找错。</summary>
    private static ScreenPoint StripPoint(ScreenRect rect) => new(rect.Left + rect.Width / 2, rect.Bottom - 1);

    private static bool RestsAtTopEdge(ScreenRect rect)
        => BarPlacement.RestsAtTopEdge(rect.Top, ScreenGeometry.WorkAreaAt(StripPoint(rect)).Top);

    private const double DockedStrip = 3;

    // 贴边弹出的滑动画：停下它的办法（一次只有一个在滑；新滑动作、收起、拖动都先停旧的）。
    private Action? _stopSlide;

    private void StopSlide()
    {
        _stopSlide?.Invoke();
        _stopSlide = null;
        Motion.Cancel(this);
    }

    /// <summary>窄条记着要贴回的那扇窗：品牌钮打开历史窗口时交给它（评审 2026-10-16 F-12「粘贴全部」）。</summary>
    internal ForegroundWindow ReturnTarget => _returnTo;

    /// <summary>
    /// 一次呼出正开着（用户需求 2026-10-10 起只有快速粘贴一种呼出）。贴完、
    /// 失焦收不收看 <see cref="AppSettings.BarPinned"/>：没钉住即贴即走、点别处
    /// 即隐；钉住了都不收。Enter/编号粘贴、Esc、筛选与键帽钉不钉同一套——差别
    /// 只有"什么时候走"。隐藏路径先清它：Hide() 会让窗口失去激活，失焦处理不能
    /// 把正在结束的这一次当成再隐藏一次的理由。
    /// </summary>
    private bool _summoned;

    /// <summary>Raised when the window is moved or resized; the owner persists geometry, throttled its own way.</summary>
    public event Action? GeometryChanged;

    /// <summary>一条从窄条粘贴出去了（Enter 或编号键）。引导「试一试」靠它打勾（票 25）。</summary>
    public event Action? Pasted;

    /// <summary>
    /// 窄条头部的图钉想要的钉住状态（票 39 / O-20 的做法，用户需求 2026-10-10
    /// 起是「常驻钉住」）：只上报一个布尔值，由拥有者经 SettingsStore 落一个
    /// 字段。窗口自己不写设置——它手里那份快照曾经能把别人的改动整份抹掉
    /// （S1/S2）。生效走 <see cref="ApplySettings"/> 回流。
    /// </summary>
    public event Action<bool>? PinWanted;

    /// <summary>头部的齿轮：打开设置。窗口只上报意愿，拥有者决定落到哪一页。</summary>
    public event Action? SettingsRequested;

    // Debug cold-path timings only; neither calls nor labels exist in Release.
    static partial void NoteColdPhase(string phase);

    public BarWindow(
        EntryStore store,
        AppIconCache icons,
        IHistoryClipboard clipboard,
        SelectionCapture capture,
        AppSettings settings,
        FileTypeIcons fileIcons,
        FileExistenceCache? fileProbe = null)
    {
        NoteColdPhase("window");
        InitializeComponent();
        NoteColdPhase("xaml");

        _store = store;
        _icons = icons;
        _clipboard = clipboard;
        _capture = capture;
        _settings = settings;
        _fileIcons = fileIcons;
        _fileProbe = fileProbe ?? new FileExistenceCache();
        _browser = new HistoryBrowser(store);

        _searchDebounce = new System.Windows.Threading.DispatcherTimer { Interval = SearchDelay };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            ApplyFilter();
        };
        TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, (_, _) => SetSearchComposition(true));
        // Esc 取消组字时可能只有一次空的 Update，没有后续 TextInput。
        TextCompositionManager.AddPreviewTextInputUpdateHandler(SearchBox, (_, e) =>
            SetSearchComposition(e.TextComposition.CompositionText.Length != 0 || e.TextComposition.Text.Length != 0));
        TextCompositionManager.AddPreviewTextInputHandler(SearchBox, (_, _) => SetSearchComposition(false));
        SearchBox.LostKeyboardFocus += (_, _) => SetSearchComposition(false);

        // A resident window goes stale: copies keep arriving while it sits
        // open. The store says so now, the moment a write lands — the old
        // two-second count probe could only see the count, so a re-copied
        // entry Touching its way back to the top never showed (O-37).
        _storeRefresh = new StoreRefresh(store, Dispatcher,
            selfWrite => RunRefresh(_refreshPolicy.StoreChanged(selfWrite)));

        // 临时预览随窄条隐藏；钉住的预览独立保留到明确关闭或宿主退出。
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
            {
                // Summon and dock restoration already loaded the real page.
                // Direct Show() also needs a page, never an interim empty one.
                if (!_storeRefresh.Active) LoadForShow();
                return;
            }
            _storeRefresh.End();
            StopSlide();
            _ocrRequest++;
            _searchDebounce.Stop();
            _preview?.TakeDown();
        };
        Closed += (_, _) =>
        {
            _storeRefresh.End();
            _preview?.TakeDown();
            _preview?.Close();
            ClosePinnedPreviews();
        };

        _previewPolicy = PreviewPolicy.For(settings, () => Environment.TickCount64);
        _refreshPolicy = new BarRefreshPolicy(settings.LightweightWhenHidden);

        // 在不在条里，决定一条外部写要不要把列表带回最新（见 StoreChanged）。
        // 预览窗不抢激活，悬停预览不算离开。
        Activated += (_, _) => _refreshPolicy.Activated();
        Deactivated += (_, _) => _refreshPolicy.Deactivated();

        // Win11 material behind the sheet (ticket 30): the window went layered
        // in XAML, which is the only surface the backdrop renders on. The
        // shell contract rides along (ticket 20): DWM draws the contour, and
        // a system that will not draws the fallback chrome instead.
        Backdrop.AttachShell(this, Shell, () => BackdropKind.Acrylic);

        // Kind is a segmented control now: four chips, one index. Each chip
        // carries its own ←→ cap（就地替换选中字形，票 21/U-07）.
        _kindChips = [KindChipAll, KindChipText, KindChipImage, KindChipFiles];
        _kindCaps = [KindCapAll, KindCapText, KindCapImage, KindCapFiles];
        SetKindIndex(0);

        // 键位即数据（§5.2/O-42）：按住 Ctrl 浮出的键帽与 tooltip 里的组合键
        // 全部从 KeyMap 来——改表即改帽，XAML 里的字只是占位。帽上文本取
        // 短形（Ctrl 正被按住时搜索帽只写 F），tooltip 取完整键。
        SearchKeyBadge.Content = KeyMap.BadgeText("search");
        FavoriteKeyBadge.Content = KeyMap.BadgeText("favorite-filter");
        TagKeyBadge.Content = KeyMap.BadgeText("tag");
        var kindCap = KeyMap.BadgeText("kind");
        foreach (var cap in _kindCaps)
        {
            cap.Content = kindCap;
        }

        FavoriteOnly.ToolTip = $"只看收藏（{KeyMap.BadgeText("favorite-filter")}）";
        TagFilter.ToolTip = $"标签筛选（{KeyMap.BadgeText("tag")} 循环）";
        KindChipAll.ToolTip = $"全部（{KeyMap.BadgeText("kind")} 切换类型）";
        SearchBox.ToolTip = "点击或按 Ctrl+F 可从数字开始搜索；Ctrl+数字按编号粘贴。F6 切换操作区。\n用空格组合正文、表达原文、备注、来源和图片文字；双语表达默认贴译文。";

        PinnedList.ItemsSource = _pinned;
        Cards.ItemsSource = _cards;

        // Always in front while it is up（用户需求 2026-10-10：「保持在最前」
        // 并进了钉住）——没钉住时它只在用户正用着它的时候开着，钉住了就该一直
        // 看得见。钉住本身是设置，不是心情（票 39）：文件怎么说，头部就怎么画。
        Topmost = true;
        SyncPinChrome();

        // 点下没激活的窄条那一刻，前台还是用户刚才所在的窗口：钉住的窄条贴回去
        // 靠这一刻记下的那扇窗。
        SourceInitialized += (_, _) =>
            System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)
                ?.AddHook(NoteClickActivation);

        RestoreGeometry();
    }

    /// <summary>New settings apply on the spot: density clamps change, hotkey label follows.</summary>
    public void ApplySettings(AppSettings settings)
    {
        // Geometry saves travel through the settings store now too (O-20),
        // and they arrive here like any other change; a mere move must not
        // rebuild the cards — that would also drop the selection.
        var affectsLayout =
            settings.BarTextLines != _settings.BarTextLines
            || settings.ContentFontSize != _settings.ContentFontSize
            || settings.BarImageHeight != _settings.BarImageHeight
            || settings.BarFileCount != _settings.BarFileCount
            || settings.BarCardTooltips != _settings.BarCardTooltips
            || settings.ShowSourceIcons != _settings.ShowSourceIcons
            || !settings.BarActions.SequenceEqual(_settings.BarActions);
        var protectionChanged = settings.ProtectEntries != _settings.ProtectEntries
            || settings.ProtectFavorites != _settings.ProtectFavorites
            || settings.ProtectPinned != _settings.ProtectPinned;
        var pinChanged = settings.BarPinned != _settings.BarPinned;
        var edgeChanged = settings.BarEdgeDock != _settings.BarEdgeDock;
        var previewChanged = settings.PreviewOnHover != _settings.PreviewOnHover
            || settings.PreviewHoverDelayMs != _settings.PreviewHoverDelayMs;

        _settings = settings;

        // 几何保存也会走这里。不能把仍然按住的 Space 和它打开的预览拆散。
        if (previewChanged)
        {
            RunPreviewCommand(_previewPolicy.BarHidden());
            _previewPolicy = PreviewPolicy.For(settings, () => Environment.TickCount64);
        }
        _refreshPolicy.ApplySettings(settings.LightweightWhenHidden);
        ArmPreviewTick();
        if (pinChanged)
        {
            SyncPinChrome();

            // 在设置页把钉住关掉时窄条开着、却不是前台：没钉住的窄条只在用户
            // 正用着它时开着，那就照失焦的规矩收起。用头部图钉关掉时它正是
            // 前台，留到下一次点别处。
            if (!settings.BarPinned && _summoned && IsVisible && !IsActive)
            {
                HideAfterFocusLost();
            }
        }

        // 贴边开关变了：开着、窄条停在顶缘就收到细条（停在别处的不挪，拥有者提示拖到顶端）；
        // 关了就展开回位。
        if (edgeChanged)
        {
            if (IsVisible && Docked)
            {
                // 用户明说要贴边，此刻开着的那一次呼出就此结束。钉住的窄条粘贴、点别处都不收，
                // 呼出标记要等到按 Esc 才清——不在这里清，开关就像没反应（从窄条的齿轮进设置正是这样）。
                _summoned = false;
                DockCollapse();
            }
            else if (!settings.BarEdgeDock && _edgeCollapsed)
            {
                // 关开关是明说的：全屏程序在前台也回位（DockExpand 的全屏闸只管鼠标扫过顶缘）。
                RestoreFromDock();
            }
        }

        // A hidden bar reloads on show. Rebuilding here could rehydrate
        // released cards and start decodes for rows nobody can see.
        if (affectsLayout && IsVisible)
        {
            Rebuild();
        }
        else if (protectionChanged)
        {
            foreach (var card in VisibleRows) card.ApplyProtection(settings);
        }
    }

    // --- the pin (用户需求 2026-10-10，接替票 39 的置顶钮) ------------------------

    /// <summary>
    /// The header pin = 常驻钉住: pinned, the bar stays after a paste and when
    /// the user clicks elsewhere; unpinned, it is gone after either. It is a
    /// mode, not a layer: it never joins the Esc stack, and Esc hides a pinned
    /// bar like any other. Only the wish is reported — the change lands
    /// through the store and returns via ApplySettings, so a failed save
    /// never leaves the pin asserting something untrue.
    /// </summary>
    private void OnPinToggle(object sender, RoutedEventArgs e)
    {
        PinWanted?.Invoke(!_settings.BarPinned);
    }

    /// <summary>
    /// The pin's face: a filled accent pin (E841) while pinned, the hollow pin
    /// (E718) in the button's own quiet colour otherwise. 卡片的"条目置顶"在
    /// 悬停托盘里只用 E718/E77A 两态，从不出现实心那一枚——U-19 要的"一个字形
    /// 一个意思"靠这一枚实心图钉与它所在的位置（头部，不在卡片上）。
    /// </summary>
    private void SyncPinChrome()
    {
        System.Windows.Automation.AutomationProperties.SetName(PinToggle,
            _settings.BarPinned ? "取消常驻钉住" : "常驻钉住窄条");
        System.Windows.Automation.AutomationProperties.SetItemStatus(PinToggle, _settings.BarPinned ? "已钉住" : "未钉住");
        if (_settings.BarPinned)
        {
            PinGlyph.Text = "\uE841";
            PinGlyph.SetResourceReference(ForegroundProperty, "Brush.Accent");
            PinToggle.ToolTip = "常驻钉住：已开启。贴完、点别处都不收起，Esc 收起；点击取消";
        }
        else
        {
            PinGlyph.Text = "\uE718";
            PinGlyph.ClearValue(ForegroundProperty);
            PinToggle.ToolTip = "常驻钉住：点击后窄条贴完、点别处都不收起";
        }
    }

    private void OnSettingsClicked(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    /// <summary>
    /// 品牌钮（§6.1 第 1 行）：单击打开管理窗——窄条是"拿回"的入口，整理
    /// 归管理窗。窗口只上报意愿，打开由拥有者（BarModule → AppShell.
    /// ShowLibrary）执行。
    /// </summary>
    public event Action? LibraryRequested;

    /// <summary>
    /// 图里的字（评审 2026-10-16 F-07）：窄条自己不认字，问这一格——OcrModule 接的
    /// 「认过给存下的，没认过当场认」。没接上（探针实例）时「复制图中文字」说一声就作罢。
    /// </summary>
    public Func<long, Task<OcrRead>>? OcrTextOf { get; set; }

    private void OnBrandClicked(object sender, RoutedEventArgs e) => LibraryRequested?.Invoke();

    /// <summary>
    /// 品牌钮两用（用户需求 2026-10-05）：按住即拖动整扇窄条；松手时窗口
    /// 没有位移的这一次按点击算——打开管理窗。HTCAPTION 的系统移动循环
    /// 而非 DragMove：DragMove 吞掉抬起，点击与拖动无法在同一枚钮上区分；
    /// 这也不是第二条 DragMove（背景拖动仍是一处，见 OnBackgroundPressed）。
    /// 拖动是手动跟手：按下捕获、移动即 SetWindowPos 实时平移——不再走 HTCAPTION
    /// 系统移动循环（透明窗上它只画轮廓不实时跟，用户实录 2026-10-20）。原地松手
    /// 这次按点击算——打开管理窗；拖过的落点交给贴边判定。
    /// </summary>
    private void OnBrandPressed(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        StartBarDrag(e, clickWhenStill: true);
    }

    /// <summary>
    /// 拖动落点定去留（用户需求 2026-10-22：拖动只改位置，不改开关）。贴边开着时拖到顶缘松手就收成
    /// 细条，落在别处就停在那里照常显示（开关不动，拖回顶缘再收）；贴边关着时拖到顶缘只是停在顶缘，
    /// 越过顶的那截拉回屏幕内。两条拖动路径共用。
    /// </summary>
    private void ApplyEdgeDockAfterDrag(ScreenRect after)
    {
        if (!IsVisible) return;
        var monitor = ScreenGeometry.LayoutAround(after);
        var atEdge = BarPlacement.RestsAtTopEdge(after.Top, monitor.Work.Top);
        FitBar(monitor);
        var origin = monitor.Clamp(new ScreenPoint(after.Left, after.Top),
            monitor.PixelsX(Width), monitor.PixelsY(Height));
        if (origin.X != after.Left || origin.Y != after.Top)
            TransientWindow.MoveTo(new System.Windows.Interop.WindowInteropHelper(this).Handle,
                origin, ZBandPolicy.FollowsHost(Topmost));

        if (atEdge && EdgeDockActive)
        {
            // 从这一刻起它是常驻贴边的窄条，不再是一次呼出：留着呼出标记，鼠标进细条就弹不出来。
            _summoned = false;
            CollapseNow();   // 拖到顶缘的那一下就要缩进去——召出状态也不例外。
        }
    }

    private void Select(BarCard? card)
    {
        if (_selected == card)
        {
            return;
        }

        if (_selected is not null)
        {
            _selected.IsSelected = false;
        }

        _selected = card;

        if (card is not null)
        {
            card.IsSelected = true;
        }
    }

    // --- showing and hiding ----------------------------------------------------

    /// <summary>
    /// 呼出窄条（快速粘贴；用户需求 2026-10-10 起唯一的呼出意图）：出现在我要
    /// 贴的地方。锚点取文本插入符——键盘呼出时用户正打字的地方，窄条左上角
    /// 落在这一行的正下方——取不到退回鼠标指针尖。搜索词清零（会话永远从全部
    /// 历史开始，系统 Win+V 的心智），搜索框预聚焦，↑↓/Enter/编号粘贴；贴完、
    /// 失焦收不收看「常驻钉住」。Shown at full opacity — per the motion rule,
    /// fade-ins from transparency never composite on WPF windows.
    ///
    /// 已经开着（钉住了，或者这一次还没结束）就不挪：窗口留在用户放的地方。
    /// 会话照样从头开始——呼出之后直接 Enter 贴的永远是最新的那条，钉不钉
    /// 都是这一个手感。
    /// </summary>
    public void SummonForPaste()
    {
        // The caret and the return target must be read before this window
        // activates itself: after Activate the foreground is us and neither
        // query would ever answer again. An open bar may itself be the
        // foreground, which is never where a paste should go back to.
        var foreground = ForegroundWindow.Current();
        var anchor = IsVisible
            ? (ScreenRect?)null
            : ScreenGeometry.CaretBounds() ?? BarPlacement.Pointer(ScreenGeometry.CursorPosition());
        SummonAt(foreground, anchor);
    }

    private void SummonAt(ForegroundWindow foreground, ScreenRect? anchor)
    {
        if (IsVisible)
        {
            NoteReturnTarget(foreground);
        }
        else
        {
            _returnTo = foreground;
        }

        // 收在顶缘细条上的窄条也「开着」、不挪，但得整条出来——只拿焦点、还缩在顶缘，呼出就像没反应。
        // 呼出要快，不滑；贴完、Esc 再收回细条。
        if (_edgeCollapsed)
        {
            RestoreFromDock(animate: false);
        }

        _summoned = true;

        // A fresh session starts unfiltered. Clearing arms the debounce; the
        // summon reads now instead (the same disarm the old quick bar did),
        // and the filter's query follows the box without a second rebuild —
        // Shown's reload is the one and only.
        SearchBox.Clear();
        _composingSearch = false;
        SetSearchIntent(false);
        _searchDebounce.Stop();

        // Choose the footer before the first measure and the count query.
        // A live undo/action message owns the slot; do not spend a hint on it.
        var teach = !_feedbackHostOpen && _firstUseHints.ShowOnSummon;
        if (teach) ShowFirstUseHint();
        else DismissFirstUseHint();
        NoteColdPhase("session");

        // Whatever changed while hidden was ignored for a reason: showing
        // again reads the world as it is now, in one go, from the newest
        // entry (the policy's Shown verdict, O-37). 会话从"全部历史"开始也
        // 意味着从最新的那条开始（验收 B2 实录 2026-10-05、用户实录 2026-10-04）。
        LoadForShow();
        NoteColdPhase("reload");
        if (anchor is { } corner)
        {
            PlaceBeside(corner);
        }

        NoteColdPhase("place");
        Show();
        NoteColdPhase("show");
        TakeKeyboard();
        if (teach && IsVisible && _hintShowing) _firstUseHints.RegisterSummon();
    }

    /// <summary>Takes the foreground and aims the search box, its query selected so typing replaces it.</summary>
    private void TakeKeyboard()
    {
        Activate();
        NoteColdPhase("activate");
        SearchBox.Focus();
        NoteColdPhase("focus");
        SearchBox.SelectAll();
        NoteColdPhase("select");
    }

    /// <summary>
    /// 记下贴回哪扇窗——窄条自己除外：钉住的窄条正是前台时再按一次快速粘贴，
    /// 前台就是它；把它记成"用户原来所在的窗口"，贴就贴进了自己的搜索框。
    /// </summary>
    private void NoteReturnTarget(ForegroundWindow candidate)
    {
        if (candidate.IsSomething
            && candidate.Handle != new System.Windows.Interop.WindowInteropHelper(this).Handle)
        {
            _returnTo = candidate;
        }
    }

    private const int WmMouseActivate = 0x21;

    /// <summary>
    /// WM_MOUSEACTIVATE 先于激活到达：此刻前台还是用户刚才所在的窗口（用户需求
    /// 2026-10-10，常驻钉住）。钉住的窄条一直开着，用户在别处打了一阵字再回来
    /// 点卡片——贴回的应是这扇窗，不是很久以前呼出那一刻的那扇。只记不拦：
    /// 激活照常发生。
    /// </summary>
    private IntPtr NoteClickActivation(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate)
        {
            NoteReturnTarget(ForegroundWindow.Current());
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// The placement body（票 26 抽出）：落点规则在 <see cref="BarPlacement"/>
    /// （Core）——左上角对准锚点（插入符那一行，取不到就是鼠标指针尖），放不下
    /// 才挪，挪也只挪到刚好放得下。
    /// </summary>
    private void PlaceBeside(ScreenRect anchor)
    {
        var corner = new ScreenPoint(anchor.Left, anchor.Top);
        var monitor = ScreenGeometry.LayoutAt(corner);
        FitBar(monitor);
        var placed = BarPlacement.Place(anchor, monitor.PixelsX(Width), monitor.PixelsY(Height), monitor.Work);

        // The very first summon happens before the window was ever shown, when
        // the handle does not exist yet — asking for it creates the HWND.
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        NoteColdPhase("placement");
        _ = helper.EnsureHandle();
        NoteColdPhase("handle");

        // The band rides with every placement (验收缺陷 A): the raw move once
        // hard-inserted HWND_TOPMOST, so a bar whose setting said "not
        // topmost" was resurrected above everything on every summon. The
        // window's own Topmost decides the band here — always on since 用户
        // 需求 2026-10-10, and the window stays the one place that says so.
        TransientWindow.MoveTo(helper.Handle, placed, ZBandPolicy.FollowsHost(Topmost));
    }

    /// <summary>
    /// Hides with the standard fade, from a painted surface, and gives focus back.
    ///
    /// The reason rides along so the policy can hold the invariant that a
    /// paste-driven hide runs the same full teardown as a toggle (票 14).
    /// </summary>
    public void Dismiss(BarHideReason reason = BarHideReason.Toggled)
    {
        // Cleared first: Hide() deactivates the window, and the Deactivated
        // handler must not read the summon that is already ending as a
        // reason to hide (and NOT restore focus) a second time.
        _summoned = false;

        // 贴边模式（用户需求 2026-10-20）：不隐藏——回到顶缘细条。Esc/粘贴
        // 都算「收回」；预览还开着时也不收（读完自然收）。停在别处的窄条照常隐藏。
        if (IsVisible && Docked && !TemporaryPreviewOpen)
        {
            RunPreviewCommand(_previewPolicy.BarHidden());
            DockCollapse();
            return;
        }

        RunPreviewCommand(_previewPolicy.BarHidden());

        // Instant hide, matching the instant summon. Fading a layered window
        // out reads as "text first, then a grey sheet" — the user's words —
        // and the system's Win+V panel, the benchmark surface, closes with no
        // exit either. For a 3-second tool, speed *is* the polish.
        DismissFirstUseHint();
        Hide();
        // A paste verifies its original target as part of delivery. Restoring
        // here would lose the verdict and could reclaim a different foreground.
        if (reason != BarHideReason.Pasted) _returnTo.Restore();
        RunRefresh(_refreshPolicy.Hidden(reason));
    }

    /// <summary>
    /// Arms the single-shot preview timer for the policy's next deadline, or
    /// stands it down when nothing is pending (O-37). Called after every
    /// policy decision: the deadline that mattered a moment ago may be gone,
    /// and a new state may have just started one.
    ///
    /// The old arrangement — a 50 ms repeating tick for as long as the bar
    /// was visible — kept the process waking twenty times a second to
    /// discover nothing had happened; the acceptance bar for O-37 is a hidden
    /// bar that wakes close to never, and a visible idle one is held to the
    /// same standard.
    /// </summary>
    private void ArmPreviewTick()
    {
        if (_previewPolicy.TimeUntilDecision() is not { } wait)
        {
            _previewTick?.Stop();
            return;
        }

        if (_previewTick is null)
        {
            _previewTick = new System.Windows.Threading.DispatcherTimer();
            _previewTick.Tick += (_, _) =>
            {
                // One-shot by design: if the decision it fired left another
                // deadline pending, RunPreviewCommand re-arms it on the way
                // out.
                _previewTick.Stop();
                RunPreviewCommand(_previewPolicy.Tick());
            };
        }

        // Zero means the deadline has already passed; a DispatcherTimer with
        // a zero interval fires at the next dispatch, which is exactly that.
        _previewTick.Interval = wait;
        _previewTick.Stop();
        _previewTick.Start();
    }

    // --- 贴边隐藏（用户需求 2026-10-20）：常驻钉住的窄条缩进顶缘只露细条，
    //     鼠标进细条展开、离开收回；全屏应用在前台时不展开。 ----------

    /// <summary>收起：窗口上移到只有细条落在工作区顶部（细条按该屏 DPI 换算）。
    /// 预览还开着时等它收（预览自己关闭会再触发一次收回）。</summary>
    private void DockCollapse()
    {
        if (!Docked || !IsVisible || _summoned)
        {
            return;
        }

        if (TemporaryPreviewOpen)
        {
            return;
        }

        CollapseNow();
    }

    /// <summary>立即收边（收起保持瞬时——动画只给细线的弹出，用户需求 2026-10-20）。
    /// 调用方自行保证贴边已开启。</summary>
    private void CollapseNow()
    {
        if (!IsVisible || _edgeCollapsed)
        {
            return;
        }

        if (TemporaryPreviewOpen)
        {
            return;
        }

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var rect))
        {
            return;
        }

        CollapseIntoStrip(handle, rect, ScreenGeometry.Displays());
    }

    private void CollapseIntoStrip(IntPtr handle, ScreenRect rect, IReadOnlyList<ScreenRect> displays)
    {
        var monitor = ScreenGeometry.LayoutAt(StripPoint(rect));
        var strip = (int)Math.Round(DockedStrip * monitor.ScaleY);

        StopSlide();
        _ocrRequest++;
        _searchDebounce.Stop();
        _edgeCollapsed = true;
        // 上方另有屏幕或任务栏时，不能把整窗历史移到那里。只保留可命中的外壳。
        _compactStrip = monitor.NeedsCompactStrip(rect.Left, rect.Width, rect.Height - strip, displays);
        if (_compactStrip)
        {
            Shell.Child.Visibility = Visibility.Collapsed;
            Height = strip / monitor.ScaleY;
        }
        var targetTop = _compactStrip ? monitor.Work.Top : monitor.Work.Top - (rect.Height - strip);
        TransientWindow.MoveTo(handle, new ScreenPoint(rect.Left, targetTop),
            ZBandPolicy.FollowsHost(Topmost));
    }

    /// <summary>细边的滑出（用户需求 2026-10-20：细线上弹出要有动画）：ease-out 平移，时长与全应用
    /// 动效一致；减少动效时一步到位。每帧跟着 WPF 的渲染节拍走、按这一帧的渲染时刻定位置——16ms 的
    /// DispatcherTimer 实测 31ms 才走一步、偶尔隔 90ms，160ms 里只落 5 帧，这就是「发卡」（2026-10-22）。</summary>
    private void SlideDockTo(IntPtr handle, int left, int targetTop)
    {
        StopSlide();

        if (!Motion.Allowed)
        {
            TransientWindow.MoveTo(handle, new ScreenPoint(left, targetTop),
                ZBandPolicy.FollowsHost(Topmost));
            return;
        }

        if (!WindowRects.TryGet(handle, out var now) || now.Top == targetTop)
        {
            return;
        }

        var startTop = now.Top;
        var duration = MotionPlan.Duration(animationsAllowed: true).TotalMilliseconds;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TimeSpan? firstFrame = null;
        var lastFrame = TimeSpan.MinValue;
        EventHandler? onFrame = null;
        Action stop = () => System.Windows.Media.CompositionTarget.Rendering -= onFrame;
        onFrame = (_, args) =>
        {
            // 同一帧可能来不止一次 Rendering：渲染时刻没变就不再挪。
            var frame = ((System.Windows.Media.RenderingEventArgs)args).RenderingTime;
            if (frame == lastFrame)
            {
                return;
            }

            lastFrame = frame;
            firstFrame ??= frame;
            var at = (frame - firstFrame.Value).TotalMilliseconds;
            var share = Math.Min(1.0, at / duration);
            var eased = 1 - Math.Pow(1 - share, 3);
            var moveStart = clock.Elapsed.TotalMilliseconds;
            TransientWindow.MoveTo(handle,
                new ScreenPoint(left, startTop + (int)Math.Round((targetTop - startTop) * eased)),
                ZBandPolicy.FollowsHost(Topmost));
            NoteSlideFrame(moveStart, clock.Elapsed.TotalMilliseconds - moveStart);
            if (share >= 1.0)
            {
                stop();
                if (ReferenceEquals(_stopSlide, stop))
                {
                    _stopSlide = null;
                    Motion.Cancel(this);
                }
            }
        };
        System.Windows.Media.CompositionTarget.Rendering += onFrame;
        _stopSlide = stop;
        Motion.Track(this, () =>
        {
            StopSlide();
            if (IsVisible) TransientWindow.MoveTo(handle, new ScreenPoint(left, targetTop), ZBandPolicy.FollowsHost(Topmost));
        });
    }

    /// <summary>滑动的一帧：起滑后第几毫秒、挪窗花了多久（Debug 探针量节奏用；发布构建里不存在）。</summary>
    partial void NoteSlideFrame(double atMs, double moveMs);

    /// <summary>展开：完整落回工作区顶部。全屏应用在前台时不展开——鼠标扫过
    /// 顶缘不该把窄条滑到视频画面上。</summary>
    private void DockExpand()
    {
        var fullscreen = FullScreenOverlay.IsForeground();
        NoteDockHover(fullscreen);
        if (fullscreen)
        {
            return;
        }

        RestoreFromDock();
    }

    partial void NoteDockHover(bool fullscreen);

    /// <summary>从细条回到工作区顶部，不问前台是谁。</summary>
    private void RestoreFromDock(bool animate = true)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var rect))
        {
            return;
        }

        var monitor = ScreenGeometry.LayoutAt(StripPoint(rect));
        var work = monitor.Work;
        if (_compactStrip)
        {
            _compactStrip = false;
            FitBar(monitor);
            Shell.Child.Visibility = Visibility.Visible;
            animate = false;
        }
        _edgeCollapsed = false;
        if (animate)
        {
            SlideDockTo(handle, rect.Left, work.Top);
            return;
        }

        StopSlide();
        TransientWindow.MoveTo(handle, new ScreenPoint(rect.Left, work.Top), ZBandPolicy.FollowsHost(Topmost));
    }

    /// <summary>
    /// 启动时把贴边的窄条放回顶缘细条：贴边是「常驻」的，不该等第一次呼出才出现。不抢焦点、
    /// 不算一次呼出（鼠标到边照常滑出）；列表按此刻的历史读一遍。
    /// </summary>
    public void ShowDocked()
    {
        if (!EdgeDockActive || IsVisible)
        {
            return;
        }

        // 新设置记住展开位置。兼容旧版把收起后的负坐标写盘的情况：
        // 顶边不在显示器内时，按露出来的那几像素找屏。
        if (_startupPosition is not { } origin) return;
        var monitor = ScreenGeometry.LayoutAt(origin);
        if (origin.Y < monitor.Work.Top)
            monitor = ScreenGeometry.LayoutAt(origin with { Y = origin.Y + monitor.PixelsY(Height) - 1 });
        if (!BarPlacement.RestsAtTopEdge(origin.Y, monitor.Work.Top)) return;
        FitBar(monitor);
        var at = monitor.Clamp(origin with { Y = monitor.Work.Top }, monitor.PixelsX(Width), monitor.PixelsY(Height));
        var handle = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
        WindowRects.ResizeLayered(handle, at.X, at.Y, monitor.PixelsX(Width), monitor.PixelsY(Height));
        LoadForShow();
        ShowActivated = false;
        Show();
        ShowActivated = true;
        CollapseNow();
    }

    /// <summary>鼠标进窗：贴边收着就展开。</summary>
    private void OnDockMouseEnter(object sender, MouseEventArgs e)
    {
        if (EdgeDockActive && _edgeCollapsed && !_summoned)
        {
            DockExpand();
        }
    }

    /// <summary>窄条自己弹出的菜单里此刻开着的那个（标签、子类型、卡片右键与子菜单、托盘「更多」、分组）。</summary>
    private Popup? OpenMenu
        => new[] { _cardMenu, _cardSubMenu, _trayMorePopup, _subtypePopup, _tagPopup, _overflowPopup, _groupMenu, _groupChooser }
            .FirstOrDefault(menu => menu is { IsOpen: true });

    /// <summary>鼠标离窗：收回细条。预览开着时等它收。</summary>
    private void OnDockMouseLeave(object sender, MouseEventArgs e)
    {
        if (!_edgeCollapsed && !_summoned && !TemporaryPreviewOpen && Docked)
        {
            // 菜单（StaysOpen=false 的 Popup）一开就把鼠标捕获拿走，窗口跟着报「离开」，人其实还在
            // 窄条上（用户实录 2026-10-22：一点标签下拉窄条就缩回顶缘，只剩菜单悬着）。等菜单收了再看。
            if (OpenMenu is { } menu)
            {
                CollapseWhenClosed(menu);
                return;
            }

            DockCollapse();
        }
    }

    private Popup? _collapseAfterMenu;

    private void CollapseWhenClosed(Popup menu)
    {
        if (ReferenceEquals(_collapseAfterMenu, menu))
        {
            return;
        }

        _collapseAfterMenu = menu;
        menu.Closed += OnDockMenuClosed;
    }

    private void OnDockMenuClosed(object? sender, EventArgs e)
    {
        ((Popup)sender!).Closed -= OnDockMenuClosed;
        _collapseAfterMenu = null;

        // 菜单项可能接着开下一层（卡片右键的子菜单、分组选择）：等这次点击处理完再看。
        Dispatcher.BeginInvoke(() =>
        {
            if (_edgeCollapsed || _summoned || !Docked)
            {
                return;
            }

            if (OpenMenu is { } next)
            {
                CollapseWhenClosed(next);
                return;
            }

            if (!CursorOverBar())
            {
                DockCollapse();
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>真实光标在不在窗口矩形里——刚收起菜单的那一拍，IsMouseOver 还没跟上。</summary>
    private bool CursorOverBar()
    {
        if (!WindowRects.TryGet(new System.Windows.Interop.WindowInteropHelper(this).Handle, out var rect))
        {
            return false;
        }

        var at = ScreenGeometry.CursorPosition();
        return at.X >= rect.Left && at.X < rect.Right && at.Y >= rect.Top && at.Y < rect.Bottom;
    }

    /// <summary>
    /// 把刷新策略的裁决应用到窗口（票 16）：重读、进轻量，命令说什么做什么。
    /// 判定本身在 <see cref="BarRefreshPolicy"/>（Core）里，有它自己的单测。
    /// </summary>
    private void RunRefresh(BarRefreshCommand command)
    {
        if (command.HasFlag(BarRefreshCommand.Reload))
        {
            ReloadData();
        }

        if (command.HasFlag(BarRefreshCommand.EnterLightweight))
        {
            EnterLightweight();
        }

        // After the reload, never before: the position is about the list as
        // it now stands.
        if (command.HasFlag(BarRefreshCommand.ScrollToNewest))
        {
            ScrollToNewest();
        }
    }

    /// <summary>
    /// While hidden, neither the cards nor the browser's pages are needed.
    /// Dropping them and trimming the working set costs a rebuild on the next
    /// summon, which Shown's Reload already does; recording never pauses,
    /// because the listener and the pipeline do not live here.
    ///
    /// Executed only on the policy's say-so — the LightweightWhenHidden gate
    /// lives in Core now.
    /// </summary>
    private void EnterLightweight()
    {
        // The cards being dropped are also the destination of every decode
        // and probe still in flight; their generation ends here.
        _cardBackfills.Invalidate();
        _pendingBackfills.Clear();
        _preview?.ReleaseOriginals();

        _browser.Release();
        _pinned.Clear();
        _cards.Clear();
        _selected = null;

        GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
        MemoryTrim.WorkingSet();
    }

    // --- geometry ----------------------------------------------------------------

    private ScreenPoint? _startupPosition;

    // 原设置文件的坐标单位是启动时的 DIP。存取均以主屏为基准，不能把副屏的局部
    // 缩放乘到整个虚拟桌面的偏移上。收起时保存展开位置，不保存屏幕外的负坐标。
    internal (double Left, double Top) SavedPosition()
    {
        if (!WindowRects.TryGet(new System.Windows.Interop.WindowInteropHelper(this).Handle, out var rect))
            return (Left, Top);
        var top = _edgeCollapsed || _stopSlide is not null ? ScreenGeometry.WorkAreaAt(StripPoint(rect)).Top : rect.Top;
        var (sx, sy) = ScreenGeometry.ScaleAt(default);
        return (rect.Left / sx, top / sy);
    }

    public double BarHeight { get; private set; }

    public double BarWidth { get; private set; }

    // 换屏只改本次的实际尺寸。首选尺寸只由用户拖右下角修改。
    private void FitBar(MonitorLayout monitor) => (Width, Height) = monitor.BarSize(BarWidth, BarHeight);

    private void RestoreGeometry()
    {
        BarWidth = Math.Max(320, _settings.BarWidth ?? Width);
        BarHeight = Math.Max(320, _settings.BarHeight ?? Height);
        var primary = ScreenGeometry.LayoutAt(default);
        if (_settings.BarLeft is { } left && _settings.BarTop is { } top)
        {
            var origin = new ScreenPoint((int)Math.Round(left * primary.ScaleX), (int)Math.Round(top * primary.ScaleY));
            var monitor = ScreenGeometry.LayoutAt(origin);
            FitBar(monitor);
            if (origin.X + monitor.PixelsX(Width) > monitor.Work.Left && origin.X < monitor.Work.Right
                && origin.Y + monitor.PixelsY(Height) > monitor.Work.Top && origin.Y < monitor.Work.Bottom)
            {
                _startupPosition = origin;
                Left = left;
                Top = top;
                return;
            }
        }

        // 从未停靠或旧屏已移除。保留首选尺寸，下一次呼出再按锚点落位。
        FitBar(primary);
        Left = primary.Work.Right / primary.ScaleX - Width - 16;
        Top = primary.Work.Top / primary.ScaleY + 16;
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);

        // 窄条被拖走时预览锚的屏幕位置即刻作废——收掉，孤悬的面板比没有
        // 面板误导得多（验收 B4 双屏拖动 20 次实录：预览留在原屏）。松手
        // 后的下一次悬停会重新开一个锚对的。第六轮的生命周期兜底覆盖了
        // 隐藏与关闭，唯独没覆盖"窗口还在、只是动了"。
        if (_preview is { IsVisible: true })
        {
            RunPreviewCommand(_previewPolicy.BarHidden());
        }

        GeometryChanged?.Invoke();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        GeometryChanged?.Invoke();
    }

    /// <summary>右下角拖把（用户需求 2026-10-28：原来只能改高）：宽高一起改，左上角不动。</summary>
    private void OnGripDrag(object sender, DragDeltaEventArgs e)
    {
        if (!WindowRects.TryGet(new System.Windows.Interop.WindowInteropHelper(this).Handle, out var rect)) return;
        var monitor = ScreenGeometry.LayoutAround(rect);
        var (width, height) = monitor.BarSize(Width + e.HorizontalChange, Height + e.VerticalChange);
        Width = Math.Min(width, Math.Max(320, (monitor.Work.Right - rect.Left) / monitor.ScaleX));
        Height = Math.Min(height, Math.Max(320, (monitor.Work.Bottom - rect.Top) / monitor.ScaleY));
        if (e.HorizontalChange != 0) BarWidth = Width;
        if (e.VerticalChange != 0) BarHeight = Height;
    }

    // --- background dragging -------------------------------------------------

    private void OnBackgroundPressed(object sender, MouseButtonEventArgs e)
    {
        // Card presses mark themselves handled, and input controls swallow
        // their own clicks, so what reaches here is genuinely background.
        StartBarDrag(e, clickWhenStill: false);
    }

    /// <summary>
    /// 整窗拖动（<see cref="LiveDrag"/>，手动跟手）。拖过的落点交给贴边判定；
    /// <paramref name="clickWhenStill"/>（品牌钮）原地松手算点击——开历史窗。
    /// </summary>
    private void StartBarDrag(MouseButtonEventArgs e, bool clickWhenStill)
    {
        PullOutForDrag();
        LiveDrag.Begin(this, e, () => ZBandPolicy.FollowsHost(Topmost), moved =>
        {
            if (moved)
            {
                if (WindowRects.TryGet(new System.Windows.Interop.WindowInteropHelper(this).Handle, out var after))
                {
                    ApplyEdgeDockAfterDrag(after);
                }
            }
            else if (clickWhenStill)
            {
                LibraryRequested?.Invoke();
            }
        });
    }

    /// <summary>
    /// 从细条（或滑出到一半）开始拖：先整条落回工作区顶，滑出动画停下。收着时窗口顶边远在屏幕上方，
    /// 落点按顶边判「拖到顶了」，往下拖不满一整个窗口高都会被贴回去；滑出的计时器也不能和拖动抢着挪窗。
    /// </summary>
    private void PullOutForDrag()
    {
        StopSlide();
        if (_edgeCollapsed)
        {
            RestoreFromDock(animate: false);
            return;
        }

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var rect))
        {
            return;
        }

        var work = ScreenGeometry.WorkAreaAt(StripPoint(rect));
        if (rect.Top >= work.Top)
        {
            return;
        }

        _edgeCollapsed = false;
        TransientWindow.MoveTo(handle, new ScreenPoint(rect.Left, work.Top), ZBandPolicy.FollowsHost(Topmost));
    }
}
