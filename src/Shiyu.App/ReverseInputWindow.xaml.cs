using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shapes;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// 反向输入框（票 43，Xtranslate 的"反向翻译输入法"）：在任何输入框里按热键，旁边出现一个小框，
/// 直接打中文；手一停 300ms 就出英文（或按提示词模板改写）；Enter 把结果贴回原来的输入框，Esc 关闭。
/// 正向的面板用来"看懂别人"，这个框用来"回复别人、写给 AI"。
///
/// <b>与面板相反，它接受焦点</b>：它要接收键盘输入（同窄条粘贴模式，ADR-0007）。失焦即隐藏，但
/// 显示后 300ms 内的失焦忽略，防止刚弹出就被自己触发关掉。
///
/// 这里只做薄壳：判定、状态机、回贴次序、摆放、前台兜底都在 Core（有单测）——
/// 窗口把按键、定时器与请求结果喂给 <see cref="ReverseInputSession"/>，照它回的
/// <see cref="ReverseInputStep"/> 做事，再照它的状态画界面。
/// </summary>
internal partial class ReverseInputWindow : Window
{
    /// <summary>与插入符的间隙（DIP）。翻到上方时它同时让底边避开插入符那一行。</summary>
    private const double GapDip = 20;

    private readonly ReverseInputSession _session = new(TimeProvider.System);
    private readonly Func<ITranslationBackend> _backend;
    private readonly ReversePaste _paste;
    private readonly Action _openSettings;
    private readonly Action<string> _tell;
    private readonly DispatcherTimer _tick = new();
    private readonly DispatcherTimer _restoreTimer = new();

    private AppSettings _settings;

    /// <summary>
    /// 用户当下选着的模板。只活在进程里，不改写默认值。
    /// 窗口是复用的实例，下次呼出仍是这个模板；启动时取
    /// <see cref="AppSettings.ReverseInputTemplateId"/>。
    /// </summary>
    private PromptTemplate _template;

    private ForegroundWindow _returnTo;
    private ReversePlacement? _placement;
    private MonitorLayout? _monitor;
    private ScreenRect _workArea => _monitor?.Work ?? default;
    private double _preferredWidth;
    private CancellationTokenSource? _inFlight;
    private PendingRestore? _pendingRestore;
    private uint _enterSequence;
    private Popup? _templateList;
    private bool _ending;
    private bool _logged;
    private bool _openingEditor;
    private ResultEditorWindow? _editor;

    /// <summary>不出声地存一条译文（原文、译文）：「自动复制译文」开着时贴回后用。</summary>
    private readonly Action<string, string>? _keepTranslation;

    /// <summary>记一条翻译记录（原文、结果、模板名）；开关与排除名单由接收方把关。</summary>
    private readonly Action<string, string, string>? _logTranslation;

    public ReverseInputWindow(
        AppSettings settings,
        Func<ITranslationBackend> backend,
        ReversePaste paste,
        Action openSettings,
        Action<string> tell,
        Action<string, string>? keepTranslation = null,
        Action<string, string, string>? logTranslation = null)
    {
        InitializeComponent();
        UpdatePinVisual();

        _settings = settings;
        _backend = backend;
        _paste = paste;
        _openSettings = openSettings;
        _tell = tell;
        _keepTranslation = keepTranslation;
        _logTranslation = logTranslation;
        _template = PromptTemplates.ResolveReverseDefault(settings);

        Backdrop.AttachShell(this, Shell, () => BackdropKind.Acrylic);

        // 拖动（用户需求 2026-10-09）：按在外框、底栏这些非控件处就拖；输入框、输出里的选字与两枚
        // chip 照旧。拖过之后长高以拖到的位置为准；只管这一次——下次呼出回到插入符旁（PlaceBeside）。
        Shell.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (DragGrip.IsGrip(e.OriginalSource, Shell))
            {
                e.Handled = true;
                DragGrip.Run(this, e, moved =>
                {
                    if (moved)
                    {
                        KeepWhereDragged();
                    }
                });
            }
        };

        _tick.Tick += (_, _) =>
        {
            _tick.Stop();
            Apply(_session.Tick());
        };

        _restoreTimer.Interval = ReversePaste.RestoreDelay;
        _restoreTimer.Tick += (_, _) => FlushPendingRestore();

        // 组字状态：WPF 的 TextBox.Text 含着组字中的拼音，防抖要知道用户是不是还在选字。
        TextCompositionManager.AddPreviewTextInputStartHandler(InputBox, (_, _) => SetComposing(true));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(InputBox, OnCompositionUpdate);
        TextCompositionManager.AddPreviewTextInputHandler(InputBox, (_, _) => SetComposing(false));
        InputBox.LostKeyboardFocus += (_, _) => SetComposing(false);
        LookupQuery.IsUndoEnabled = false;
        InputProps.SetPlaceholder(LookupQuery, "搜原文、译文，或输入一句话查术语");
        TextCompositionManager.AddPreviewTextInputStartHandler(LookupQuery, (_, _) => SetLookupComposition(true));
        TextCompositionManager.AddPreviewTextInputUpdateHandler(LookupQuery, (_, e) =>
            SetLookupComposition(e.TextComposition.CompositionText.Length != 0 || e.TextComposition.Text.Length != 0));
        TextCompositionManager.AddPreviewTextInputHandler(LookupQuery, (_, _) => SetLookupComposition(false));
        LookupQuery.LostKeyboardFocus += (_, _) => SetLookupComposition(false);

        // 从编辑器回到输入框之后，下一次失焦重新走普通规则。
        Activated += (_, _) => DetachEditor();
        IsVisibleChanged += (_, e) =>
        {
            if (!(bool)e.NewValue)
            {
                EndSession();
            }
        };

        ApplySize(settings);
        InputBox.GotKeyboardFocus += (_, _) => RestorePointerButtons();
        LookupQuery.GotKeyboardFocus += (_, _) => RestorePointerButtons();
        CommandStrip.SizeChanged += (_, _) =>
        {
            if (LookingUp) return;
            var narrow = CommandStrip.ActualWidth < 400;
            Grid.SetRow(HintText, narrow ? 1 : 0);
            Grid.SetColumn(HintText, narrow ? 0 : 1);
            Grid.SetColumnSpan(HintText, narrow ? 3 : 1);
            HintText.MaxWidth = narrow ? double.PositiveInfinity : 144;
            if (!_resizing) FitHeightCap();
        };
        CornerResize.Attach(this, ResizeGrip, new Size(MinWidthDip, ReverseInputPlacement.MinHeightDip),
            resizing: (_, height) =>
            {
                _resizing = true;
                InputBox.MaxHeight = ComposeLimits(height).Input;
            },
            committed: (width, height) =>
            {
                _resizing = false;
                _preferredWidth = width;
                _userMaxHeight = height;
                KeepWhereDragged();
                SizeWanted?.Invoke(width, height);
            });
    }

    // --- 右下角拖拽改尺寸（用户需求 2026-10-28）-------------------------------------------

    private const double DefaultWidthDip = 440;
    private const double MinWidthDip = 320;

    /// <summary>用户拖出来的整窗高度上限；null = 没拖过，照旧只受工作区限制。</summary>
    private double? _userMaxHeight;

    /// <summary>正拖着右下角：这时候不按插入符那套规则挪窗（翻到上方时它会钉住底边往上长）。</summary>
    private bool _resizing;

    /// <summary>拖完了：宽、高上限（DIP），由拥有者写进设置。</summary>
    public event Action<double, double>? SizeWanted;

    private void ApplySize(AppSettings settings)
    {
        _preferredWidth = Math.Max(MinWidthDip, settings.ReverseWidth ?? DefaultWidthDip);
        Width = _monitor?.FitWidth(_preferredWidth) ?? _preferredWidth;
        _userMaxHeight = settings.ReverseMaxHeight is { } height ? Math.Max(ReverseInputPlacement.MinHeightDip, height) : null;
    }

    private (double Window, double Input) ComposeLimits(double requested)
    {
        var workHeightDip = _monitor?.HeightDip ?? double.MaxValue;
        var chrome = Shell.Margin.Top + Shell.Margin.Bottom + Shell.BorderThickness.Top + Shell.BorderThickness.Bottom
            + ComposeHost.Margin.Top + ComposeHost.Margin.Bottom + CommandStrip.Margin.Top
            + Math.Max(32, CommandStrip.ActualHeight);
        return ReverseInputPlacement.ComposeHeights(requested, workHeightDip, chrome, OutputScroll.Visibility == Visibility.Visible);
    }

    private void FitHeightCap()
    {
        if (_resizing) return;
        var bounds = ComposeLimits(LookingUp ? double.MaxValue : _userMaxHeight ?? double.MaxValue);
        MaxHeight = bounds.Window;
        InputBox.MaxHeight = bounds.Input;
    }

    /// <summary>
    /// 设置变了：运行时模板只在它自己的默认模板或循环列表真的变了时才被覆盖，别处改了无关的设置、
    /// 或面板的默认模板，用户在输入框里切到的模板原样保留；自建模板被改了正文、被删了，跟着变。
    /// </summary>
    public void ApplySettings(AppSettings settings)
    {
        _template = PromptTemplates.ReconcileReverse(_settings, settings, _template);
        _settings = settings;
        ApplySize(settings);
        if (IsVisible) FitHeightCap();
        if (LookingUp) RequestLookup();
    }

    // --- 呼出与收起 ---------------------------------------------------------------------

    /// <summary>
    /// 热键、托盘、探针共用的呼出：记下前台窗口 → 在插入符旁摆好 → 激活并聚焦输入框。
    /// 已经开着时再按一次就是收起（与 Esc 同：回到原窗口、不贴）。
    /// </summary>
    public void Summon()
    {
        if (IsVisible)
        {
            CancelAndClose();
            return;
        }

        // 激活之前记下前台窗口、读插入符：激活之后前台就是我们自己，GetGUIThreadInfo 再也答不出
        // 用户那边的插入符了（窄条粘贴模式同一个顺序）。托盘菜单刚收起时前台可能还是拾语自己的
        // 消息窗口——那不是"用户原来所在的窗口"，不记。
        var foreground = ForegroundWindow.Current();
        _returnTo = foreground.IsSomething && !foreground.BelongsToThisProcess ? foreground : default;
        OpenAt(ScreenGeometry.CaretPosition() ?? ScreenGeometry.CursorPosition());
        if (_ending) return;
        Activate();
        EnsureForeground();
        if (_ending) return;
        InputBox.Focus();
        Keyboard.Focus(InputBox);
    }

    private void OpenAt(ScreenPoint anchor)
    {
        // 上一次的原文、输出与方向都不带进新的一次；运行时模板沿用。
        _ending = false;
        Apply(_session.Open(_template, _settings.PromptTemplatesApply));
        InputBox.Clear();
        RenderState();

        PlaceBeside(anchor);
        Show();
        Reposition();
    }

    /// <summary>
    /// 激活被前台锁挡下时（Activate 不保证成功）：本窗口没在前台，键盘输入就到不了输入框。
    /// 前台兜底序列正是干这个的——这里用它把自己抢到前台。已经在前台时什么都不发。
    /// </summary>
    private void EnsureForeground()
    {
        var self = new ForegroundWindow(new WindowInteropHelper(this).Handle);
        if (!self.IsForeground)
        {
            self.Restore();
        }
    }

    /// <summary>
    /// 摆放：锚点是插入符的左下角（取不到退到鼠标），位置交给 <see cref="ReverseInputPlacement"/>
    /// （复用 BadgePlacement 的翻转与钳制）。DPI 缩放取自显示器本身而不是 WPF——首次呼出时窗口还没有
    /// PresentationSource，WPF 会悄悄按 1.0 算（票 30 的教训）。
    /// </summary>
    private void PlaceBeside(ScreenPoint anchor)
    {
        var monitor = ScreenGeometry.LayoutAt(anchor);
        _monitor = monitor;
        Width = monitor.FitWidth(_preferredWidth);

        // 整窗 80–800，矮屏上随工作区，拖过右下角就不超过拖出来的高度；输出区的上限随之收紧，
        // 免得输入框与输出加起来超过整窗上限。
        MinHeight = ReverseInputPlacement.MinHeightDip;
        FitHeightCap();

        // 还没显示过：没有 ActualHeight，量一遍内容拿到真实的起始高度。
        Measure(new Size(Width, double.PositiveInfinity));
        var heightDip = ReverseInputPlacement.ClampHeightDip(DesiredSize.Height, monitor.HeightDip);
        var width = monitor.PixelsX(Width);
        var height = monitor.PixelsY(heightDip);

        _placement = ReverseInputPlacement.Place(
            anchor,
            width,
            height,
            _workArea,
            monitor.PixelsY(GapDip));

        // 首次呼出时句柄还不存在，要它就是创建它。物理像素直接落位，绕开按显示器缩放的坐标系。
        var helper = new WindowInteropHelper(this);
        _ = helper.EnsureHandle();
        TransientWindow.MoveTo(
            helper.Handle,
            _placement.PositionFor(width, height, _workArea),
            ZBand.Topmost);
    }

    /// <summary>
    /// 内容长高、缩短之后重新落位：翻到上方时底边贴着锚点、向上长（y + 旧高 − 新高），下方时顶边不动。
    /// 用窗口此刻真实的物理像素高度算——不信 WPF 的 DIP 与缩放。
    /// </summary>
    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e) => Reposition();

    private void Reposition()
    {
        if (!IsVisible || _resizing || IsMouseCaptured || _placement is not { } placement)
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var rect))
        {
            return;
        }

        var position = placement.PositionFor(rect.Width, rect.Height, _workArea);
        if (position.X != rect.Left || position.Y != rect.Top)
        {
            TransientWindow.MoveTo(handle, position, ZBand.Topmost);
        }
    }

    /// <summary>
    /// 用户把窗口拖到了别处：此后的长高以拖到的位置为准（<see cref="ReverseInputPlacement.Dragged"/>），
    /// 钳的是它此刻所在的那块屏幕——拖到另一台显示器上也不会被拽回原来那台。
    /// </summary>
    private void KeepWhereDragged()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var rect))
        {
            return;
        }

        _placement = ReverseInputPlacement.Dragged(new ScreenPoint(rect.Left, rect.Top));
        var monitor = ScreenGeometry.LayoutAround(rect);
        _monitor = monitor;
        Width = monitor.FitWidth(_preferredWidth);
        FitHeightCap();
        UpdateLayout();
        Reposition();
    }

    /// <summary>
    /// 失焦即隐藏，但显示后 300ms 内的失焦忽略（防止刚弹出就被自己触发关掉）。只隐藏，不还原前台：
    /// 焦点此刻正落在用户点下去的窗口上，Restore 只会把它抢回来。模板列表开着时它是我们自己的弹层，
    /// 不算失焦。
    /// </summary>
    private void OnLostFocus(object? sender, EventArgs e)
    {
        if (!IsVisible || _ending || Pinned || _openingEditor
            || _templateList is { IsOpen: true } || !_session.ShouldHideOnFocusLoss())
        {
            return;
        }

        if (_editor is { } editor)
        {
            // Show 并不保证编辑器一定获准激活；不能因为它还开着就永久忽略普通失焦。
            CheckHandoff(editor);
            return;
        }

        LogSettled();
        HideNow();
    }

    /// <summary>
    /// 不贴回就关窗（Esc、失焦、再按一次热键）时，屏幕上落定的结果照样记进翻译记录：用户可能
    /// 是看完、用鼠标选了几句就走了。还在跑的、对着旧输入的不记——那不是这句话的答案。
    /// </summary>
    private void LogSettled()
    {
        // 钉住贴回后再关、Hide 引起的重入失焦，都不是另一份翻译。
        if (!_logged && _session.SettledOutput is { } output)
        {
            _logged = true;
            _logTranslation?.Invoke(_session.Text, output, _session.Template.Name);
        }
    }

    private void EndSession()
    {
        if (_ending) return;
        _ending = true;
        LeaveLookup();
        RestorePointerButtons();
        DetachEditor();
        _tick.Stop();
        _session.Escape();
        CancelInFlight();
        CloseTemplateList();
    }

    private void HideNow()
    {
        EndSession();
        Pinned = false;
        UpdatePinVisual();
        Hide();
    }

    // --- 钉住（用户需求 2026-10-19）：钉着就不自动收起（失焦、贴完），一直在屏幕上 ---------

    /// <summary>钉着时不走任何自动收起；Esc 第一击先取消钉，第二击才收窗。</summary>
    private bool Pinned { get; set; }

    private void OnPinToggle(object sender, RoutedEventArgs e)
    {
        if (Pinned)
        {
            Unpin();
        }
        else
        {
            Pin();
        }
    }

    private void Pin()
    {
        Pinned = true;
        UpdatePinVisual();
    }

    private void Unpin()
    {
        Pinned = false;
        UpdatePinVisual();
    }

    /// <summary>钉着时不被 Esc 直接关掉：第一击取消钉，第二击才收窗。</summary>
    private void OnEscapeKey()
    {
        if (Pinned)
        {
            // The first Escape keeps the window, not the old authorization
            // to paste a reply that has not arrived yet.
            if (_session.WantCommit) Apply(_session.Escape());
            Unpin();
            return;
        }

        CancelAndClose();
    }

    private void UpdatePinVisual()
    {
        PinGlyphFull.Visibility = Pinned ? Visibility.Visible : Visibility.Collapsed;
        PinGlyphEmpty.Visibility = Pinned ? Visibility.Collapsed : Visibility.Visible;
        var state = Pinned ? "已钉住：保持显示 · 点一下取消" : "钉住，保持显示";
        PinButton.ToolTip = state;
        System.Windows.Automation.AutomationProperties.SetName(PinButton, state);
        System.Windows.Automation.AutomationProperties.SetItemStatus(PinButton, Pinned ? "已钉住" : "未钉住");
    }

    /// <summary>Esc：取消在途请求并关闭，不贴回；回到原来的窗口（与窄条的 Esc 同）。</summary>
    private void CancelAndClose()
    {
        if (_ending) return;
        var restore = IsActive && !_openingEditor && _editor is null;
        LogSettled();
        HideNow();
        if (restore) _returnTo.Restore();
    }

    // --- 键盘 ---------------------------------------------------------------------------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // IME：WPF 里组字中的按键以 Key.ImeProcessed 到达，组字中的 Enter、Esc、Tab 一律交给输入法。
        // 不要照搬窄条的"ImeProcessed 归一到真实键"——那是为了让字母动作在中文输入法下也能触发
        // （票 24/26），这里要的恰恰相反：Enter 在组字时是"选字上屏"，不是"贴回"。
        if (e.Handled || e.Key == Key.ImeProcessed || _session.Composing)
        {
            return;
        }

        // 模板列表是一层：Esc 先收它；选模板的 Enter 也不能变成贴回。
        if (_templateList is { IsOpen: true })
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseTemplateList();
                InputBox.Focus();
            }
            return;
        }

        if (InputManager.Current.IsInMenuMode) return;
        var modifiers = Keyboard.Modifiers;
        if (LookingUp)
        {
            LookupKey(e, modifiers);
            return;
        }

        if (RouteCommandKey(e, modifiers)) return;

        switch (e.Key)
        {
            case Key.F when modifiers == ModifierKeys.Control && Expressions is not null:
                e.Handled = true;
                if (!e.IsRepeat) OnLookup(this, e);
                break;

            case Key.Enter:
                e.Handled = HandleEnter(modifiers, e.IsRepeat);
                break;

            case Key.Escape:
                e.Handled = true;
                if (!e.IsRepeat) OnEscapeKey();
                break;

            case Key.Tab when (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0:
                // Tab 在这里是"循环方向"，不是焦点导航；不拦的话焦点会走到两枚 chip 上。
                e.Handled = true;
                Apply(_session.CycleDirection());
                break;

            case Key.E when modifiers == ModifierKeys.Control:
                // 与面板的模板按钮共用同一个循环列表（票 42 的 TemplateCycle）。
                e.Handled = true;
                CycleTemplate();
                break;
        }
    }

    private bool HandleEnter(ModifierKeys modifiers, bool repeat)
    {
        // Shift+Enter belongs to the multiline editor. Only plain Enter
        // expresses an intent to send a result back to the original app.
        if (modifiers == ModifierKeys.Shift) return false;
        if (modifiers == ModifierKeys.None && !repeat) EnterResult();
        return true;
    }

    // Tab in the editor changes direction. F6 deliberately enters the
    // command row; only there do Tab and Enter belong to buttons.
    private Button? _keyboardButton;

    private void RestorePointerButtons()
    {
        if (_keyboardButton is not { } previous) return;
        _keyboardButton = null;
        previous.Focusable = false;
    }

    private bool RouteCommandKey(KeyEventArgs e, ModifierKeys modifiers)
    {
        if (e.Key == Key.Escape && _session.WantCommit) return false;
        var source = e.OriginalSource as Button;
        if (source is not null && e.Key == Key.Enter)
        {
            // WPF may invoke the paste button even for modified Enter.
            // Only let the first plain press activate a focused button.
            e.Handled = e.IsRepeat || modifiers != ModifierKeys.None;
            return true;
        }
        var f6 = e.Key == Key.F6 && modifiers == ModifierKeys.None;
        var tab = source is not null && e.Key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift;
        if (!f6 && !tab && !(source is not null && e.Key == Key.Escape)) return false;
        e.Handled = true;
        if (e.IsRepeat || _session.WantCommit) return true;
        if (source is not null && !tab)
        {
            FocusManager.SetFocusedElement(this, InputBox);
            if (IsActive) InputBox.Focus();
            RestorePointerButtons();
            return true;
        }

        Button[] order = [CopyResult, EditResult, KeepExpression, ErrorSettingsButton, DirectionChip,
            TemplateChip, LookupButton, PinButton, EnterButton];
        var available = order.Where(b => b.IsVisible && b.IsEnabled).ToArray();
        if (available.Length == 0) return true;
        var from = Array.IndexOf(available, source);
        var delta = modifiers == ModifierKeys.Shift ? -1 : 1;
        var target = available[(from + delta + available.Length) % available.Length];
        RestorePointerButtons();
        if (!target.Focusable)
        {
            _keyboardButton = target;
            target.Focusable = true;
        }
        FocusManager.SetFocusedElement(this, target);
        if (IsActive) target.Focus();
        return true;
    }

    private void CycleTemplate()
    {
        Apply(_session.CycleTemplate(PromptTemplates.Cycle(_settings)));
        _template = _session.RuntimeTemplate;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ending) Apply(_session.TextChanged(InputBox.Text));
    }

    // 候选上屏前 TextBox 可能已经含有最终文字。提交或取消时未必再发 TextChanged，
    // 因此组字状态改变后也要同步防抖计时器；关窗失焦不能再启动请求。
    private void SetComposing(bool composing)
    {
        if (_ending || _session.Composing == composing) return;
        _session.SetComposing(composing);
        ArmTick();
    }

    /// <summary>组字被取消（Esc、退格删空）时没有最后一次提交事件：组字文本空了就算结束。</summary>
    private void OnCompositionUpdate(object sender, TextCompositionEventArgs e)
    {
        if (e.TextComposition.CompositionText.Length == 0 && e.TextComposition.Text.Length == 0)
        {
            SetComposing(false);
        }
    }

    // --- 把会话的回应做成事 ----------------------------------------------------------------

    private void Apply(ReverseInputStep step)
    {
        if (_ending) return;
        // 在途的请求：有新的运行或明确的取消，旧的就作废。序号已经保证它的结果不会上屏，
        // 这里再把它真的停下来——省 token，也别让一次没人要的流继续占着连接。
        if (step.CancelRun || step.Run is not null)
        {
            CancelInFlight();
        }

        if (step.Run is { } run)
        {
            _logged = false;
            KeepExpression.Content = "收藏表达";
            KeepExpression.IsEnabled = true;
            AutomationProperties.SetName(KeepExpression, "收藏表达");
            OutputDoc.ResetSelection();
            StartRun(run);
        }

        RenderState();
        ArmTick();

        // Enter 等待的译文若在交出焦点后才到，只展示。不能抢回前台贴进其他窗口。
        if (step.Paste is { } text && IsVisible && IsActive && !_openingEditor && _editor is null && !LookingUp)
        {
            Commit(text);
        }
    }

    private void CancelInFlight()
    {
        var previous = _inFlight;
        _inFlight = null;
        previous?.Cancel(); // 释放留给 StartRun 的 finally，后台任务可能还没开始读令牌。
    }

    private void ArmTick()
    {
        if (_session.TimeUntilTick() is not { } wait)
        {
            _tick.Stop();
            return;
        }

        _tick.Interval = wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(1);
        _tick.Stop();
        _tick.Start();
    }

    /// <summary>
    /// 开一次请求。结果按序号交回会话——过期的（输入又变了、换了方向、Esc）它自己丢掉。
    /// async void 里逃出去的异常是进程级崩溃（O-05），所以整个包在 try 里：失败收敛成状态，
    /// 界面给的是人话，不是异常。
    /// </summary>
    private async void StartRun(ReverseRun run)
    {
        var cancellation = _inFlight = new CancellationTokenSource();
        var token = cancellation.Token;
        bool Current() => ReferenceEquals(_inFlight, cancellation) && !_ending;

        // 出字的节拍（用户实录 2026-10-15，同翻译框）：流在后台线程上读；中间结果每一份都是到此为止
        // 的全文，只记下最新的一份，按节拍在 UI 线程上以低于输入的优先级交给会话——原来每一片都同步
        // 交、当场整篇重排。交付之后才到的那一份，会话自己会丢（不再是跑着的那一轮）。
        var cadence = new RenderCadence(RenderCadence.Default);
        var clock = Stopwatch.StartNew();
        var latest = new LatestPartial();

        try
        {
            var backend = _backend();
            var outcome = await Task.Run(() => ReverseInputRunner.RunAsync(
                run,
                backend,
                (seq, text) =>
                {
                    latest.Set(seq, text);
                    StreamRefresh.Request(Dispatcher, cadence, clock, () =>
                    {
                        if (Current() && latest.Take() is { } partial)
                        {
                            Apply(_session.Partial(partial.Seq, partial.Text));
                        }
                    });
                },
                token));

            if (Current()) Apply(ReverseInputRunner.Deliver(_session, outcome));
        }
        catch (Exception failure)
        {
            if (!Current()) return;
            Log.Event(LogEvent.TranslationFailed, failure, ("reverse", 1));
            Apply(_session.Failed(run.Seq, failure, failure.Message));
        }
        finally
        {
            if (ReferenceEquals(_inFlight, cancellation))
            {
                _inFlight = null;
            }

            cancellation.Dispose();
        }
    }

    /// <summary>后台线程上到的最新一份中间结果；UI 线程取走时清空。</summary>
    private sealed class LatestPartial
    {
        private readonly object _gate = new();
        private (int Seq, string Text)? _value;

        public void Set(int seq, string text)
        {
            lock (_gate)
            {
                _value = (seq, text);
            }
        }

        public (int Seq, string Text)? Take()
        {
            lock (_gate)
            {
                var value = _value;
                _value = null;
                return value;
            }
        }
    }

    // --- 回贴 ---------------------------------------------------------------------------

    private void EnterResult()
    {
        if (_ending || !IsVisible || _session.Composing || LookingUp) return;
        // 400ms 内又贴一次时先结清上一次的借用。按 Enter 的时刻才是用户的意图，
        // 不能等到译文生成完才记下序列号，那会把等待期间的新复制当成可覆盖的旧内容。
        FlushPendingRestore();
        _enterSequence = _paste.ClipboardSequence;
        Apply(_session.Enter());
    }

    private void Commit(string text)
    {
        var target = _returnTo;
        var sequence = _enterSequence;
        if (sequence == 0 || sequence != _paste.ClipboardSequence)
        {
            HintText.Text = "剪贴板已有新内容，未粘贴。再按 Enter 可重试。";
            return;
        }

        // 翻译记录：贴回的就是这一次的结果，贴不贴得成都记（用户要的是这段文字）。记模型给的原文。
        LogSettled();

        // 贴回的是框里看到的样子（评审 2026-10-16 F-02：原文的 `**`、`#` 贴进微信就原样留在聊天框里，
        // 已知问题挂了四个版本）。留在剪贴板上、存进历史的也是这一份——用户粘贴出来的就是它。
        text = MarkdownText.PasteText(text);
        if (!Pinned)
        {
            // 钉着就不收：文字留在框里，改几个词还能再贴一次。
            HideNow();
        }

        // 「自动复制译文」（用户需求 2026-10-05）：只管翻译——看实际发给后端的模板，改写类
        // （提示词优化等）的结果照旧只是运输。开着时译文不出声地存入历史（窄条里就能找到），
        // 贴完也留在剪贴板上、不还原。贴不贴得成都存：用户要的是这段译文。
        var keep = _settings.AutoCopyTranslation && _session.Template.Kind == PromptTemplateKind.Translate;
        if (keep)
        {
            _keepTranslation?.Invoke(_session.Text, text);
        }

        var result = _paste.Send(text, target, sequence, keep);
        if (result.Outcome != PasteOutcome.Pasted)
        {
            _tell(result.Delivery.Feedback("译文"));
        }

        if (result.Pending is { } pending)
        {
            _pendingRestore = pending;
            _restoreTimer.Stop();
            _restoreTimer.Start();
        }
    }

    /// <summary>
    /// 还原剪贴板：序列号没变才还，带排除标记的、有写不回去的格式的不还（判定都在 Core）。写回失败
    /// 要留下痕迹——这是用户会真正在意的那种失败。
    /// </summary>
    private void FlushPendingRestore()
    {
        _restoreTimer.Stop();
        if (_pendingRestore is not { } pending)
        {
            return;
        }

        _pendingRestore = null;
        var settled = _paste.Settle(pending);
        if (settled.Verdict == RestoreVerdict.Restore && !settled.Restored)
        {
            Log.Event(LogEvent.ClipboardRestoreFailed, ("reverse", 1));
        }
    }

    // --- 画界面 -------------------------------------------------------------------------

    /// <summary>
    /// 照会话的状态画界面：取舍都在 Core（<see cref="ReverseInputSession"/>），这里只照着显示。
    /// 输出：旧输出淡显（次级色）、流式中尾部挂静态光标块；失败时人话替它占位。
    /// </summary>
    private void RenderState()
    {
        InputProps.SetPlaceholder(
            InputBox,
            _session.Template.Kind == PromptTemplateKind.Rewrite
                ? "写好需求，按 Enter 整理"
                : "在这里打字，手一停就出译文");

        DirectionChip.Visibility = _session.DirectionVisible ? Visibility.Visible : Visibility.Collapsed;
        DirectionLabel.Text = _session.DirectionLabel;
        DirectionChip.ToolTip = "方向（Tab 切换）";
        AutomationProperties.SetName(DirectionChip, _session.DirectionChipName);

        TemplateChip.Visibility = _session.TemplateChipVisible ? Visibility.Visible : Visibility.Collapsed;
        TemplateName.Text = _session.RuntimeTemplate.Name;
        TemplateChip.ToolTip = $"{_session.RuntimeTemplate.Name} · 点击选择提示词模板，Ctrl+E 切换";
        AutomationProperties.SetName(TemplateChip, _session.TemplateChipName);

        LookupButton.Visibility = Expressions is null ? Visibility.Collapsed : Visibility.Visible;
        HintText.Text = Expressions is not null && _session.Status == ReverseInputStatus.Empty
            ? "Ctrl+F 查表达 · Enter 贴回" : _session.Hint;

        EnterButton.IsEnabled = _session.CanEnter;
        EnterButton.ToolTip = $"{_session.EnterAction}（Enter）";
        AutomationProperties.SetName(EnterButton, _session.EnterButtonName);

        RenderOutput();
    }

    private void RenderOutput()
    {
        var failed = _session.Status == ReverseInputStatus.Failed;
        var output = _session.Output;
        var follow = _session.Running && StreamScroll.ShouldFollow(OutputScroll, !OutputDoc.Selection.IsEmpty);

        // 旧输出淡显：次级色（读得清、又明显不是"现在的答案"）。
        OutputDoc.SetResourceReference(ForegroundProperty, _session.OutputFaded ? "Brush.TextSecondary" : "Brush.Text");

        // 按 Markdown 排（用户需求 2026-10-10，ADR-0014）；流式中尾部挂与面板相同的静态 accent
        // 光标块（票 22，与字同高——字号随内容字号走）。同一个框从流式到结算一直能选取复制
        // （用户需求 2026-10-05）；同一段字不重排——每次状态变化都会走到这里，重排会抹掉用户
        // 正在拖的选区。贴回、自动复制拿的仍是 _session.Output 原文。
        OutputDoc.Show(output, streaming: _session.Running);
        OutputDoc.Visibility = output.Length > 0 || _session.Running ? Visibility.Visible : Visibility.Collapsed;
        ResultActions.Visibility = _session.SettledOutput is not null && !_session.WantCommit
            ? Visibility.Visible : Visibility.Collapsed;
        KeepExpression.Visibility = Expressions is not null && _session.Template.Kind == PromptTemplateKind.Translate
            ? Visibility.Visible : Visibility.Collapsed;

        if (failed)
        {
            // 失败态用 TranslationUserErrorMapper 的人话（与面板一致）：标题与说明是人话，
            // 原始异常不进界面。附"去设置"——最常见的失败是还没配好服务。
            var error = TranslationUserErrorMapper.Describe(_session.Failure, _session.FailureMessage);
            ErrorBar.Title = error.Title;
            ErrorBar.Message = error.Detail;
            ErrorBar.IsOpen = true;
            ErrorBar.Visibility = Visibility.Visible;
            ErrorActions.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorBar.Visibility = Visibility.Collapsed;
            ErrorActions.Visibility = Visibility.Collapsed;
        }

        var visibility = OutputDoc.Visibility == Visibility.Visible || failed ? Visibility.Visible : Visibility.Collapsed;
        if (OutputScroll.Visibility != visibility)
        {
            OutputScroll.Visibility = visibility;
            FitHeightCap();
        }

        // 正在回读或选字时，下一段回答不能夺走阅读位置。
        if (follow)
        {
            OutputScroll.ScrollToEnd();
        }
    }

    private void OnEditOutput(object sender, RoutedEventArgs e)
    {
        if (!IsVisible || _ending || _openingEditor || _session.SettledOutput is null || _session.WantCommit) return;
        if (OutputTarget() is not { } target) return;
        DetachEditor();
        _openingEditor = true;
        try
        {
            // Show 既可能同步引起 Deactivated，也可能先返回。只保护这次交接，不钉住、
            // 不重开会话、不改贴回目标；独立编辑器关闭也不向这里写回。
            if (App.EditResult(target) is { IsVisible: true } editor && !_ending)
            {
                _editor = editor;
                editor.Deactivated += OnEditorDeactivated;
                editor.Closed += OnEditorClosed;
            }
        }
        finally
        {
            _openingEditor = false;
        }
    }

    private void OnEditorDeactivated(object? sender, EventArgs e)
    {
        if (sender is ResultEditorWindow editor) CheckHandoff(editor);
    }

    private void CheckHandoff(ResultEditorWindow editor)
    {
        // Deactivated 可能紧接着 Closed，或焦点回到输入框；等这一轮激活结束再判断。
        Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_editor, editor) || editor.IsActive) return;
            DetachEditor();
            if (!IsActive) OnLostFocus(this, EventArgs.Empty);
        }, DispatcherPriority.Background);
    }

    private void OnEditorClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _editor)) DetachEditor();
    }

    private void DetachEditor()
    {
        if (_editor is not { } editor) return;
        _editor = null;
        editor.Deactivated -= OnEditorDeactivated;
        editor.Closed -= OnEditorClosed;
    }

    private void OnCopyOutput(object sender, RoutedEventArgs e)
    {
        if (_session.SettledOutput is null || _session.WantCommit) return;
        if (OutputTarget() is not { } text) return;
        HintText.Text = _paste.Leave(text) ? "已复制" : "复制失败，请重试";
    }

    private string? OutputTarget()
    {
        var text = OutputDoc.EditableText;
        if (text.Length > 0) return text;
        HintText.Text = "译文已更新，请重新选择文字";
        return null;
    }

    // --- 回车按钮 -------------------------------------------------------------------------

    /// <summary>
    /// 回车按钮（用户需求 2026-10-13）：点它就是按一下 Enter，走同一个 <see cref="ReverseInputSession.Enter"/>——
    /// 跑、贴回或重试。输入法正在组字时不动：键盘上的 Enter 这时归输入法，按钮跟它一致。
    /// 按钮不拿焦点，点完键盘还在输入框里，接着打字、再按 Enter 都照旧。
    /// </summary>
    private void OnEnterButtonClick(object sender, RoutedEventArgs e)
        => EnterResult();

    // --- chip -----------------------------------------------------------------------------

    private void OnDirectionChipClick(object sender, RoutedEventArgs e)
    {
        Apply(_session.CycleDirection());
        InputBox.Focus();
    }

    /// <summary>
    /// 点模板 chip 弹出完整列表，包括不在 Ctrl+E 循环里的模板。反向输入框接受焦点，所以普通的弹出
    /// 菜单在这里没有面板那样的焦点问题；仍用与窄条同款的自绘 Popup（窄条的菜单同样不是系统菜单）。
    /// </summary>
    private void OnTemplateChipClick(object sender, RoutedEventArgs e)
    {
        if (_templateList is { IsOpen: true })
        {
            CloseTemplateList();
            return;
        }

        var list = _templateList = new Popup
        {
            Child = BarWindow.WithPopupFont(
                TemplateMenu.Build(PromptTemplates.All(_settings), _session.RuntimeTemplate.Id, PickTemplate)),
            PlacementTarget = TemplateChip,
            Placement = PlacementMode.Top,
            StaysOpen = false,
            AllowsTransparency = true,
        };
        list.Opened += (_, _) => BarWindow.FlipIntoWorkArea(list);
        list.IsOpen = true;
    }

    private void PickTemplate(PromptTemplate template)
    {
        CloseTemplateList();
        Apply(_session.SelectTemplate(template));
        _template = _session.RuntimeTemplate;
        InputBox.Focus();
    }

    private void CloseTemplateList()
    {
        if (_templateList is not null)
        {
            _templateList.IsOpen = false;
            _templateList = null;
        }
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        // 设置窗要落到焦点上，输入框留在原地只会挡视线：关掉，不贴。
        HideNow();
        _openSettings();
    }

    // --- 关停 ---------------------------------------------------------------------------

    /// <summary>应用退出时：在途请求取消、没还的剪贴板还回去（退出不该把译文留在用户的剪贴板上）。</summary>
    public void CloseForGood()
    {
        EndSession();
        FlushPendingRestore();
        Close();
    }
}
