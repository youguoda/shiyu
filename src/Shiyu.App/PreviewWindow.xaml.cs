using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// The full-content preview panel (ticket 17): hold Space or rest the pointer
/// on a card, and the whole entry appears beside the bar — text scrollable,
/// images at true proportion, files with every path.
///
/// The panel opens at its final size. That size is computed before anything is
/// shown, from numbers the database already has: wrapped line count for text
/// (measured with the real font, which is arithmetic, not layout), pixel size
/// for images, row count for files. A window that grew after appearing would
/// read as a guess.
///
/// Like the badge it never activates, so reading it costs the user nothing.
/// Keys therefore arrive at the bar that owns it, not here.
/// </summary>
internal partial class PreviewWindow : Window
{
    private readonly FileTypeIcons _fileIcons;

    /// <summary>
    /// The existence verdicts shared with the bar's cards (O-36): reading a
    /// verdict is a dictionary lookup, never a disk round-trip — an offline
    /// network original used to freeze this panel on the spot.
    /// </summary>
    private readonly FileExistenceCache _fileProbe;

    /// <summary>
    /// Drops every decode and probe this panel still has in flight. Invalidated
    /// each time the panel moves to another card: a late original must never
    /// overwrite the next card's picture, and late verdicts must not strike
    /// through the wrong rows.
    /// </summary>
    private readonly BackfillGate _backfills = new();

    /// <summary>The file-row views, for restyling when the probes answer.</summary>
    private readonly List<(FileRow File, TextBlock Name)> _fileRows = [];

    /// <summary>The entry the panel is showing right now.</summary>
    public long CardId { get; private set; }

    /// <summary>The card filled into the panel; the very same card again leaves the content alone.</summary>
    private BarCard? _shown;

    /// <summary>Raised when the pointer comes to rest on the panel — the bar suspends its close buffer.</summary>
    public event Action? PointerRestingOnPanel;

    public event Action? PointerLeftPanel;

    public PreviewWindow(FileTypeIcons fileIcons, FileExistenceCache fileProbe)
    {
        InitializeComponent();
        System.Windows.Automation.AutomationProperties.SetItemStatus(PinButton, "未钉住");
        _fileIcons = fileIcons;
        _fileProbe = fileProbe;

        // 变换组只建一次：滚轮/拖拽每拍原地改值（每拍 new 一组既造垃圾又整幅失效重绘）。
        _imageTransform.Children.Add(_imageScaleTransform);
        _imageTransform.Children.Add(_imageOriginTransform);
        ImageHost.SizeChanged += (_, _) =>
        {
            if (_usesRegions) ApplyImageTransform();
        };
        ((FrameworkElement)ImageHost.Parent).SizeChanged += (_, _) => RefreshDetail();
        Closed += (_, _) =>
        {
            StopSlide();
            _backfills.Invalidate();
            CancelWheel();
            _zoomSettle?.Stop();
            CancelDetail();
            ReleaseOriginals();
            ImageHost.Source = null;
        };
        EditHost.TextChanged += (_, _) =>
        {
            DraftState.Visibility = HasEditedText ? Visibility.Visible : Visibility.Collapsed;
            if (DiscardChoice.IsVisible) SetDiscardChoice(false);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var helper = new WindowInteropHelper(this);

        // The band is whatever ShowFor last decided (验收缺陷 B): the birth
        // style once OR-ed the topmost bit in unconditionally, so a preview
        // born while the bar was unpinned floated above windows the bar was
        // under. _band defaults to Topmost — ShowFor sets it before the first
        // handle exists, so this reads the right value at birth.
        TransientWindow.MakeNonActivating(helper.Handle, _band);

        // The shell contract (§4.7, ticket 20): DWM paints the contour, the
        // XAML paints surface only. A system that refuses the attributes gets
        // the self-drawn stroke and shadow instead.
        if (!DwmEffects.TryApplyPanel(helper.Handle))
        {
            Backdrop.DegradeShell(Root);
        }

        // WS_EX_NOACTIVATE alone is not enough: a click that lands on
        // focusable content inside (a scrollable body, say) makes WPF raise
        // the window to foreground anyway. Answering WM_MOUSEACTIVATE with
        // MA_NOACTIVATE closes that path at the source — reading the panel
        // never costs the user their caret.
        if (HwndSource.FromHwnd(helper.Handle) is { } source)
        {
            source.AddHook(RefuseActivation);
        }

        // 钉住工作台的指针交互（滚轮缩放、拖拽平移）。双击复位登记在拖拽之前：
        // 双击命中即复位并标记已处理，单按才会落到拖拽。
        MouseWheel += OnWorkbenchWheel;
        MouseLeftButtonDown += OnWorkbenchDoubleClick;
        MouseLeftButtonDown += OnWorkbenchPress;
        MouseLeftButtonDown += OnWorkbenchDragWindow;
        MouseMove += OnWorkbenchMove;
        MouseLeftButtonUp += OnWorkbenchRelease;
        ImageHost.LostMouseCapture += (_, _) =>
        {
            _imageDragging = false;
            RefreshDetail();
        };
        EditHost.KeyDown += OnWorkbenchEditKey;
    }

    private const int WmMouseActivate = 0x21;

    private const int MaNoActivate = 3;

    private IntPtr RefuseActivation(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!Pinned && msg == WmMouseActivate)
        {
            handled = true;
            return (IntPtr)MaNoActivate;
        }

        return IntPtr.Zero;
    }

    // --- showing ----------------------------------------------------------------

    /// <summary>
    /// The z band this panel currently lives in. The panel is bound to the
    /// bar: it opens beside the bar's cards and follows the bar's own band
    /// (票 39 关置顶降级). ShowFor refreshes it before every landing.
    /// </summary>
    private ZBand _band = ZBand.Topmost;

    /// <summary>
    /// Shows (or moves) the panel for a card, anchored beside a card rectangle
    /// in physical pixels. The size is decided first, the position second, and
    /// the content last — the shape never changes once on screen.
    ///
    /// Both scale and work area belong to the anchor, not a previous HWND.
    /// </summary>
    public void ShowFor(BarCard card, ScreenRect anchor, bool slide, ZBand band)
    {
        // Band first, before anything can create the handle: birth style,
        // WPF's own Topmost, and every SetWindowPos below all read it, so the
        // panel never lands one step outside the bar's tier.
        _band = band;
        Topmost = band == ZBand.Topmost;

        // Called back mid fade-out (Space released and pressed again within
        // the fade): the panel stays, so the fade must not finish by hiding it.
        var resuming = _takingDown;
        if (resuming)
        {
            _takingDown = false;
            Motion.CancelFade(this);
            Opacity = 1;
        }

        // 钉着的预览独占：别的卡片不再夺走它（取消钉后才恢复悬停规则）。
        if (Pinned && !ReferenceEquals(card, _shown))
        {
            return;
        }

        // 钉着的预览位置归用户：拖到哪算哪，同卡再显（悬停回环、空格重按）
        // 不再回锚——回锚会把用户拖走的位置拽回去。
        if (Pinned)
        {
            return;
        }

        // 未钉的常态：每次显示都把「永不激活」摆回去（钉住的一轮摘过它，
        // 同一句柄会跨显示复用——预览不能带着可激活的样子复活）。
        if (!Pinned)
        {
            TransientWindow.MakeNonActivating(new System.Windows.Interop.WindowInteropHelper(this).Handle, _band);
        }

        StopSlide();
        var monitor = ScreenGeometry.LayoutAround(anchor);
        var changedMonitor = _monitor != monitor;
        UseMonitor(monitor, ShowsTeaching(card));
        var (width, height) = Measure(card, monitor.ScaleX);
        Width = monitor.FitWidth(width);
        Height = Math.Min(height, monitor.HeightDip);

        var wasVisible = IsVisible;

        // The same card again (a held key's repeat, the pointer coming back
        // from the panel): its content stays as it is. Filling it anew put the
        // thumbnail back over an original that had already landed and dropped
        // the decode in flight — at a key repeat's pace the picture flickered
        // between blurry and sharp (用户实录 2026-10-09).
        if (!wasVisible || resuming || !ReferenceEquals(card, _shown) || changedMonitor)
        {
            // Everything this panel had in flight describes the previous card;
            // its results are dropped the moment the panel moves on (O-36).
            _backfills.Invalidate();
            _fullOriginalFor = null;
            Fill(card, monitor.ScaleX);
            _shown = card;
            CardId = card.Id;
        }

        var placed = PreviewPlacement.Place(
            anchor,
            monitor.PixelsX(Width),
            monitor.PixelsY(Height),
            monitor.Work,
            gap: (int)Math.Round(PreviewPlacement.Gap * monitor.ScaleX));

        if (!wasVisible)
        {
            // The spike's rule: a layered window appears at full opacity — a
            // fade-in from transparent never composites. First placement is a
            // jump, not a slide: there is nothing to slide from.
            Opacity = 1;
            BeginAnimation(OpacityProperty, null);
            var helper = new WindowInteropHelper(this);
            _ = helper.EnsureHandle();
            TransientWindow.MoveTo(helper.Handle, placed, _band);
            Show();
            return;
        }

        if (slide && !changedMonitor && Motion.Allowed)
        {
            // A retarget glides: the same panel carried across reads as one
            // continuous thing, where a close-and-reopen reads as flicker.
            // The glide is driven in physical pixels on purpose — WPF's
            // Left/Top know nothing of a window positioned by SetWindowPos
            // and would snap it back to a stale value mid-animation.
            SlideTo(placed);
        }
        else
        {
            var handle = new WindowInteropHelper(this).Handle;
            TransientWindow.MoveTo(handle, placed, _band);
        }
    }

    private System.Windows.Threading.DispatcherTimer? _slide;

    private void StopSlide()
    {
        _slide?.Stop();
        Motion.Cancel(this);
    }

    /// <summary>
    /// Lerps the window to its new spot with SetWindowPos over the standard
    /// fast duration — reduced motion lands here as one instant step, the
    /// same deal every other motion in the app gets.
    /// </summary>
    private void SlideTo(ScreenPoint target)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (Shiyu.Windows.WindowRects.TryGet(handle, out var current))
        {
            var start = new ScreenPoint(current.Left, current.Top);
            var duration = MotionPlan.Duration(animationsAllowed: true);
            var clock = Stopwatch.StartNew();

            void Step(ScreenPoint at) => TransientWindow.MoveTo(handle, at, _band);

            _slide = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16),
            };

            void Land()
            {
                StopSlide();
                if (IsVisible && !Pinned && !_takingDown) Step(target);
            }
            Motion.Track(this, Land);
            _slide.Tick += (_, _) =>
            {
                var elapsed = clock.Elapsed;
                if (elapsed >= duration)
                {
                    Land();
                    return;
                }

                var progress = duration.Ticks == 0 ? 1.0 : (double)elapsed.Ticks / duration.Ticks;
                var eased = 1 - Math.Pow(1 - progress, 3);

                Step(new ScreenPoint(
                    (int)Math.Round(start.X + (target.X - start.X) * eased),
                    (int)Math.Round(start.Y + (target.Y - start.Y) * eased)));
            };

            _slide.Start();
        }
        else
        {
            TransientWindow.MoveTo(handle, target, _band);
        }
    }

    /// <summary>A fade-out is running; <see cref="ShowFor"/> calling the panel back cancels it.</summary>
    private bool _takingDown;

    /// <summary>Removes the panel. The fade starts from a painted surface, so it composites.
    /// 钉住（用户需求 2026-10-19）挡住一切自动收起；结构性的收起（宿主关闭、钉着的卡片被删）
    /// 带 force 照常执行——预览不能比宿主活得久，也不能钉着一张已删条目当幽灵。</summary>
    public void TakeDown(bool force = false)
    {
        if (!IsVisible || _takingDown)
        {
            return;
        }

        if (Pinned && !force)
        {
            // 钉着：任何自动收起都无效。
            return;
        }

        StopSlide();
        Pinned = false;
        _takingDown = true;

        // 工作台随会话结束：编辑框（含草稿）、芯片、色块、缩放全还原；图钉与元信息行
        // 一并复位——强拆（删卡）也走这里，否则下一张预览带着上一张的样子（票 29）。
        _backfills.Invalidate();
        TeardownWorkbench();
        UpdatePinVisual();

        TemporaryPreviewEnded?.Invoke();
        Motion.FadeOut(this, () =>
        {
            if (!_takingDown)
            {
                // expected: 淡出途中被叫回来了——面板留着，这次淡出作废。
                return;
            }

            _takingDown = false;
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
            Hide();
            // Only after the fade really ends. A retarget during the fade
            // still owns its new card, and a pinned preview never comes here.
            if (IsVisible) return;
            _shown = null;
            CardId = 0;
            ReleaseTextBody();
            FilesBody.Children.Clear();
            _fileRows.Clear();
            ImageHost.Source = null;
        });
    }

    // --- 钉住（用户需求 2026-10-19）：钉着就不随悬停收起，一直在屏幕最上 ---------

    /// <summary>钉着时不走任何收起，也不被其他卡片夺走；只显示预览正文（元信息行与教学行收起）。</summary>
    private bool Pinned { get; set; }

    /// <summary>此刻钉着（宿主据此把它挪到一旁，好让下一张卡开新的一扇）。</summary>
    internal bool IsPinned => Pinned;

    internal bool IsTemporary => IsVisible && !Pinned && !_takingDown;
    internal event Action? TemporaryPreviewEnded;

    // Esc 会藏起编辑框，不能靠 Visibility 判断草稿是否还在。
    private string _savedDraft = string.Empty;
    internal bool HasEditedText => Pinned && _shown?.Kind == EntryKind.Text
        && !string.Equals(EditHost.Text, _savedDraft, StringComparison.Ordinal);

    internal required Func<bool> TryReservePin { get; init; }

    private void OnPinToggle(object sender, RoutedEventArgs e) => TogglePin();

    /// <summary>图钉与 Ctrl+T（用户需求 2026-10-28）同一个动作：钉着就取消，没钉就钉上。</summary>
    internal void TogglePin()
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
        if (!IsVisible || _takingDown || !TryReservePin())
        {
            return;
        }

        // 悬停切卡的最后几帧不能把已经钉住、拖走的工作台拉回旧锚点。
        StopSlide();
        Pinned = true;

        // 会话式窗口化：摘掉「永不激活」，点击与打字才进得来（用户点钉就是授权）。
        TransientWindow.MakeActivatable(new System.Windows.Interop.WindowInteropHelper(this).Handle, _band);
        UpdatePinVisual();
        SetupWorkbench();
        TemporaryPreviewEnded?.Invoke();
    }

    /// <summary>取消钉：预览的使命到此为止——立即收起，悬停规则恢复。</summary>
    private void Unpin()
    {
        if (HasEditedText)
        {
            SetDiscardChoice(true);
            FocusWorkbench(KeepDraft);
            return;
        }
        CloseWorkbench();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (HasEditedText && !e.Cancel)
        {
            e.Cancel = true;
            Unpin();
        }
    }

    private void SetDiscardChoice(bool asking)
    {
        HeaderRow.IsEnabled = ActionRow.IsEnabled = EditHost.IsEnabled = !asking;
        DiscardChoice.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusWorkbench(UIElement element)
    {
        FocusManager.SetFocusedElement(this, element);
        if (IsActive) element.Focus();
    }

    private void OnWorkbenchCommandKey(object sender, KeyEventArgs e)
    {
        if (!Pinned || _square || e.Handled || e.Key == Key.ImeProcessed) return;
        if (DiscardChoice.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (!e.IsRepeat) OnResumeEdit(this, e);
            }
            else if (e.Key == Key.F6 || (e.Key == Key.Enter && e.IsRepeat)) e.Handled = true;
            return;
        }
        if (e.Key != Key.F6 || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (e.OriginalSource == EditHost && EditResultButton.IsVisible) FocusWorkbench(EditResultButton);
        else if (EditHost.IsVisible) FocusWorkbench(EditHost);
        else if (ResumeEdit.IsVisible) FocusWorkbench(ResumeEdit);
        else if (PinButton.IsVisible) FocusWorkbench(PinButton);
    }

    private void OnDiscardDraft(object sender, RoutedEventArgs e)
    {
        if (DiscardChoice.IsVisible && HasEditedText) CloseWorkbench();
    }

    private void OnResumeEdit(object sender, RoutedEventArgs e)
    {
        SetDiscardChoice(false);
        ResumeEdit.Visibility = Visibility.Collapsed;
        TextHost.Visibility = Visibility.Collapsed;
        EditHost.Visibility = Visibility.Visible;
        FocusWorkbench(EditHost);
    }

    private void CloseWorkbench()
    {
        Pinned = false;
        TransientWindow.MakeNonActivating(new System.Windows.Interop.WindowInteropHelper(this).Handle, _band);
        UpdatePinVisual();
        TakeDown(force: true);
    }

    private void UpdatePinVisual()
    {
        PinButton.Focusable = Pinned;
        PinGlyphFull.Visibility = Pinned ? Visibility.Visible : Visibility.Collapsed;
        PinGlyphEmpty.Visibility = Pinned ? Visibility.Collapsed : Visibility.Visible;
        var state = Pinned ? "已钉住 · 点击取消并关闭预览" : "钉住预览（Ctrl+T）";
        PinButton.ToolTip = state;
        System.Windows.Automation.AutomationProperties.SetName(PinButton, state);
        System.Windows.Automation.AutomationProperties.SetItemStatus(PinButton, Pinned ? "已钉住" : "未钉住");

        // 干净模式：钉着只留预览正文，元信息行与教学行都收。
        WhenText.Visibility = Pinned ? Visibility.Collapsed : Visibility.Visible;
        KindText.Visibility = Pinned ? Visibility.Collapsed : Visibility.Visible;
        TeachHost.Visibility = Pinned ? Visibility.Collapsed : Visibility.Visible;
        EditResultButton.Visibility = Pinned && _shown?.Kind == EntryKind.Text
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnEditResult(object sender, RoutedEventArgs e)
    {
        if (_shown is not { Kind: EntryKind.Text } card) return;
        App.EditResult(EditHost.IsVisible && EditHost.SelectionLength > 0
            ? EditHost.SelectedText : EditHost.Text, card.SourceApp, card.Expression?.SourceApp);
    }

    /// <summary>
    /// 工作台动作（用户需求 2026-10-20）：动作行的芯片点下去，带着此刻的
    /// 文本与条目交给宿主（窄条）执行——预览自己不持有剪贴板与库。
    /// </summary>
    internal event Action<string, long, string>? WorkbenchAction;

    /// <summary>动作行的一枚芯片：显示名 + 动作名。</summary>
    private sealed record WorkbenchChip(string Label, string Action);

    // --- 钉住工作台（用户需求 2026-10-20）：文字可编、图片可缩放，动作按形态出 ---------

    // 图片的缩放状态（用户需求 2026-10-28，算术在 PreviewImageZoom）：_zoom 是显示尺寸 ÷ 原图一比一的尺寸，
    // _natural 是一比一时的 DIP 尺寸，_fitZoom 是打开时塞进面板的那一档。屏幕装得下时框贴着图、弹窗跟着变；
    // 装不下时框停在上限，_overflow 是框内倍率，_imageOrigin 是框内平移。
    // 只有快速缩小、等外框跟上时，框内倍率才会短暂小于 1。
    private double _zoom = 1;
    private double _fitZoom = 1;
    private (double Width, double Height) _natural;
    private double _overflow = 1;
    private Point _imageOrigin = new(0, 0);

    /// <summary>双击缩成的小方块（再双击回到原图一比一）。</summary>
    private bool _square;

    private bool _imageDragging;
    private Point _dragStart;

    // 滚轮/拖拽共用的变换组（构造时挂一次，此后原地改值）。
    private readonly TransformGroup _imageTransform = new();
    private readonly ScaleTransform _imageScaleTransform = new();
    private readonly TranslateTransform _imageOriginTransform = new();

    // 芯片点击 handler 只登记一次（SetupWorkbench 每次 Pin 都跑——重复登记会让
    // 一次点击触发多次动作）。
    private bool _workbenchWired;

    /// <summary>外框的内边距：阅读时（XAML 里的 12,10），与钉住后当编辑器用时。</summary>
    private static readonly Thickness ReadingPadding = new(12, 10, 12, 10);

    private static readonly Thickness EditingPadding = new(6, 6, 6, 6);

    /// <summary>
    /// 钉住那一刻把窗变成工作台：文本类正文换编辑框、颜色给色块、动作行按
    /// 形态出芯片；图片初始化缩放变换。取消钉（TeardownWorkbench）全部还原。
    /// </summary>
    private void SetupWorkbench()
    {
        var card = _shown;
        if (card is null)
        {
            return;
        }

        var isText = card.Kind != EntryKind.Image && card.Kind != EntryKind.Files;
        SubtypeColor colour = default;
        var isColour = card.Subtype == EntrySubtype.Color
            && SubtypeColor.TryParse(card.Text, out colour);
        if (isColour)
        {
            SwatchHost.Background = new SolidColorBrush(
                System.Windows.Media.Color.FromArgb(colour.A, colour.R, colour.G, colour.B));
        }
        SwatchHost.Visibility = isColour ? Visibility.Visible : Visibility.Collapsed;

        EditHost.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
        TextHost.Visibility = isText ? Visibility.Collapsed : TextHost.Visibility;
        EditHost.Text = isText ? card.Text : string.Empty;
        _savedDraft = EditHost.Text;
        DraftState.Visibility = Visibility.Collapsed;

        // 当编辑器用时留白要少（用户需求 2026-10-28）：外框的 12/10 加编辑框自己的内边距，字四周空出二十多 DIP。
        Root.Padding = isText ? EditingPadding : ReadingPadding;

        ActionRow.Items.Clear();

        // 芯片点击走附加事件：模板里的按钮点下去，带着自己的动作名。路由事件里
        // sender 是挂 handler 的 ActionRow，按钮在 OriginalSource 里——判 sender 的
        // 旧写法恒不命中，芯片一次都没触发过（票 29）。handler 只登记一次。
        if (!_workbenchWired)
        {
            _workbenchWired = true;
            ActionRow.AddHandler(
                System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
                new RoutedEventHandler((_, args) =>
                {
                    if (Pinned && !DiscardChoice.IsVisible
                        && args.OriginalSource is System.Windows.Controls.Button { DataContext: WorkbenchChip chip }
                        && _shown is { } card)
                    {
                        var text = WorkbenchText();
                        if (chip.Action == "save-as-new" && string.IsNullOrWhiteSpace(text)) return;
                        WorkbenchAction?.Invoke(chip.Action, card.Id, text);
                        if (chip.Action == "save-as-new" && WorkbenchAction is not null)
                        {
                            _savedDraft = text;
                            DraftState.Visibility = Visibility.Collapsed;
                        }
                    }
                }));
        }

        foreach (var chip in WorkbenchChipsFor(card))
        {
            ActionRow.Items.Add(chip);
        }

        ActionRow.Visibility = _square ? Visibility.Collapsed : Visibility.Visible;
        TeachHost.Visibility = Visibility.Collapsed;
        WhenText.Visibility = Visibility.Collapsed;
        KindText.Visibility = Visibility.Collapsed;
        if (!_square)
        {
            // 关掉悬停教学时，初次测量没有给底部动作留位置。钉住不能挤掉正文。
            var extra = ShowsTeaching(card) ? 0 : TeachRowHeight;
            var width = isText ? Math.Max(Width, 320) : Width;
            var height = Math.Min(Height + extra, _monitor.HeightDip);
            if (width != Width || height != Height)
            {
                ResizeAround(width, height, 0, 0);
            }
        }
    }

    private void TeardownWorkbench()
    {
        CancelWheel();
        CancelDetail();
        EditHost.Text = string.Empty;   // 草稿不跨显示——下一张不许带着上一张的编辑。
        _savedDraft = string.Empty;
        SetDiscardChoice(false);
        DraftState.Visibility = ResumeEdit.Visibility = Visibility.Collapsed;
        Root.Padding = ReadingPadding;
        ActionRow.Items.Clear();
        ActionRow.Visibility = Visibility.Collapsed;
        EditHost.Visibility = Visibility.Collapsed;
        SwatchHost.Visibility = Visibility.Collapsed;
        _imageDragging = false;
        _zoomSettle?.Stop();
        _zoomingUntil = 0;
        if (ImageHost.IsMouseCaptured) ImageHost.ReleaseMouseCapture();
        LeaveSquare();
        _zoom = _fitZoom;
        _overflow = 1;
        _imageOrigin = new Point(0, 0);
        ApplyImageTransform();
        _fullOriginalFor = null;
    }

    /// <summary>按形态给动作芯片（评审方案 2026-10-20 的每形态表）。表本体提纯在
    /// Shiyu.Core/WorkbenchChips（可单测），这里只做视图模型映射。</summary>
    private static IReadOnlyList<WorkbenchChip> WorkbenchChipsFor(BarCard card)
        => WorkbenchChips.For(card.Kind, card.Subtype)
            .Select(chip => new WorkbenchChip(chip.Label, chip.Action))
            .ToList();

    /// <summary>动作行此刻的文本：编辑框里改过的算数，没编辑就是原文。</summary>
    private string WorkbenchText()
        => _shown?.Kind == EntryKind.Text ? EditHost.Text : (_shown?.Text ?? string.Empty);

    private void ApplyImageTransform()
    {
        // 变换组构造时建好、此后原地改值；框内放大时降 Linear 重采样——
        // HighQuality 的 Fant 每拍全图重滤是渲染线程的大头，框贴着图时换回 HighQuality。
        _imageScaleTransform.ScaleX = _overflow;
        _imageScaleTransform.ScaleY = _overflow;
        _imageOriginTransform.X = _imageOrigin.X;
        _imageOriginTransform.Y = _imageOrigin.Y;
        if (_usesRegions && !_square && _overflow > 1.001 && ImageHost.ActualWidth > 0 && ImageHost.ActualHeight > 0)
        {
            // A rounded 20-pixel short edge can otherwise cost hundreds of
            // pixels on the long edge. Map both axes to the actual source.
            _imageScaleTransform.ScaleX = _natural.Width * _zoom / ImageHost.ActualWidth;
            _imageScaleTransform.ScaleY = _natural.Height * _zoom / ImageHost.ActualHeight;
            _imageOriginTransform.X = Math.Round(_imageOrigin.X * _deviceScale) / _deviceScale;
            _imageOriginTransform.Y = Math.Round(_imageOrigin.Y * _deviceScale) / _deviceScale;
        }
        if (!ReferenceEquals(ImageHost.RenderTransform, _imageTransform))
        {
            ImageHost.RenderTransform = _imageTransform;
        }

        RenderOptions.SetBitmapScalingMode(
            ImageHost, _overflow > 1.001 || _zoomingUntil > Environment.TickCount64 ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality);

        var shownPixels = Math.Max(_natural.Width, _natural.Height) * _zoom * Math.Max(1.0, _deviceScale);
        if (!_square && _zoom > _fitZoom * 1.001 && ImageHost.Source is BitmapSource source
            && shownPixels > Math.Max(source.PixelWidth, source.PixelHeight) + 1)
        {
            LoadFullOriginal();
        }
        RefreshDetail();
    }

    // --- 弹窗跟着图片走（用户需求 2026-10-28）---------------------------------------------

    /// <summary>图片框四周的面板开销（DIP）：内边距、标题行，教学行显示时再加它那一行。</summary>
    private (double Width, double Height) ImageChrome()
        => (PreviewSizing.ChromeHorizontal,
            PreviewSizing.ChromeVertical + (Pinned || TeachHost.Visibility == Visibility.Visible ? TeachRowHeight : 0));

    /// <summary>预览所在屏的工作区（物理像素）与它的缩放：图片框能长到多大、窗口往哪儿收，都看它。</summary>
    private MonitorLayout _monitor;

    private void UseMonitor(MonitorLayout monitor, bool extraRow)
    {
        _monitor = monitor;
        var (w, h) = PreviewSizing.ImageBounds(monitor.WidthDip, monitor.HeightDip);
        ImageBounds = (Math.Max(PreviewSizing.MinWidth, monitor.FitWidth(w)),
            Math.Max(PreviewSizing.MinHeight, Math.Min(h, monitor.HeightDip - (extraRow ? TeachRowHeight : 0))));
    }

    // 钉住的窗口不再跟随窄条。只更新屏幕与缩放，不重新 Fill 卡片或重开编辑器。
    private void FinishWorkbenchDrag(bool moved)
    {
        if (!moved || !Pinned || !IsVisible || _shown is not { } card
            || !WindowRects.TryGet(new WindowInteropHelper(this).Handle, out var rect)) return;

        var monitor = ScreenGeometry.LayoutAround(rect);
        var changed = monitor != _monitor;
        UseMonitor(monitor, extraRow: true);
        if (changed && card.Kind == EntryKind.Image && card.PixelWidth > 0 && card.PixelHeight > 0)
        {
            CancelWheel();
            UpdateImageMetrics(card, monitor.ScaleX);
            if (_square) EnterSquare();
            else SetZoom(_zoom, anchor: null, keepPosition: true);
        }
        ResizeAround(Width, Height, 0, 0);
    }

    /// <summary>
    /// 缩放到 <paramref name="zoom"/>：光标下（<paramref name="anchor"/>，图片内容坐标；null = 框中心）那一点的
    /// 图像位置不动。框贴着图时挪窗口来保持，框停在上限后改框内平移。窗口最后收进工作区。
    /// </summary>
    private void SetZoom(double zoom, Point? anchor, bool deferShrink = false, bool keepPosition = false)
    {
        if (_natural.Width <= 0 || _natural.Height <= 0)
        {
            return;
        }

        var (chromeWidth, chromeHeight) = ImageChrome();
        var maxWidth = _monitor.WidthDip * 0.96 - chromeWidth;
        var maxHeight = _monitor.HeightDip * 0.96 - chromeHeight;
        var (boxWidth, boxHeight, overflow) =
            PreviewImageZoom.Layout(_natural.Width, _natural.Height, zoom, maxWidth, maxHeight, _deviceScale,
                cropToViewport: _usesRegions);

        // 用已绘制的两轴变换还原锚点。区域图短边可能已完整显示，只有长边需要平移。
        var oldWidth = ImageHost.ActualWidth > 0 ? ImageHost.ActualWidth : boxWidth;
        var oldHeight = ImageHost.ActualHeight > 0 ? ImageHost.ActualHeight : boxHeight;
        var p = anchor ?? new Point(oldWidth / 2, oldHeight / 2);
        var (fx, fy) = (p.X / oldWidth, p.Y / oldHeight);
        var q = _imageTransform.Transform(p);
        var (qx, qy) = (q.X, q.Y);

        // A screen-wide cap alone is insufficient: at an edge the window
        // cannot grow symmetrically around the pointer. Let the viewport
        // take only the reachable area, keeping the requested pixel scale.
        if (anchor is not null && (boxWidth > oldWidth || boxHeight > oldHeight)
            && WindowRects.TryGet(new WindowInteropHelper(this).Handle, out var rect))
        {
            var work = _monitor.Work;
            var padX = Math.Max(0, ActualWidth - chromeWidth - oldWidth) / 2;
            var padY = Math.Max(0, ActualHeight - chromeHeight - oldHeight) / 2;
            var displayedWidth = _natural.Width * zoom;
            var displayedHeight = _natural.Height * zoom;
            var reachableWidth = PreviewImageZoom.AnchoredExtent(oldWidth, displayedWidth, qx - fx * displayedWidth,
                (rect.Left - work.Left) / _monitor.ScaleX + padX, (work.Right - rect.Right) / _monitor.ScaleX + padX);
            var reachableHeight = PreviewImageZoom.AnchoredExtent(oldHeight, displayedHeight, qy - fy * displayedHeight,
                (rect.Top - work.Top) / _monitor.ScaleY + padY, (work.Bottom - rect.Bottom) / _monitor.ScaleY + padY);
            if (reachableWidth < boxWidth || reachableHeight < boxHeight)
            {
                (boxWidth, boxHeight, overflow) = PreviewImageZoom.Layout(_natural.Width, _natural.Height, zoom,
                    Math.Min(maxWidth, reachableWidth), Math.Min(maxHeight, reachableHeight), _deviceScale,
                    cropToViewport: _usesRegions);
            }
        }
        var (shownWidth, shownHeight) = (boxWidth * overflow, boxHeight * overflow);

        // 分层窗口每次改尺寸都要重建绘制表面。连续缩小时先在现有表面上
        // 按光标位置缩图，停手后一次收紧外框；放大仍立即扩窗，不能裁掉新内容。
        if (deferShrink && overflow == 1 && boxWidth < oldWidth && boxHeight < oldHeight)
        {
            _zoom = zoom;
            _overflow = Math.Min(boxWidth / oldWidth, boxHeight / oldHeight);
            _imageOrigin = new Point(
                Math.Clamp(qx - p.X * _overflow, 0, oldWidth * (1 - _overflow)),
                Math.Clamp(qy - p.Y * _overflow, 0, oldHeight * (1 - _overflow)));
            ApplyImageTransform();
            return;
        }

        if (_usesRegions && overflow > 1.001)
        {
            if (anchor is null) (qx, qy) = (boxWidth / 2, boxHeight / 2);
            (shownWidth, shownHeight) = (_natural.Width * zoom, _natural.Height * zoom);
        }
        var width = Math.Max(PreviewSizing.MinWidth, boxWidth + chromeWidth);
        var height = Math.Max(PreviewSizing.MinHeight, boxHeight + chromeHeight);
        var dx = qx - fx * shownWidth + PreviewImageZoom.CenteringShift(oldWidth, ActualWidth, boxWidth, width, chromeWidth);
        var dy = qy - fy * shownHeight + PreviewImageZoom.CenteringShift(oldHeight, ActualHeight, boxHeight, height, chromeHeight);
        Point PanAt(double x, double y) => new(
            PreviewImageZoom.ClampOrigin(x, boxWidth, shownWidth / boxWidth),
            PreviewImageZoom.ClampOrigin(y, boxHeight, shownHeight / boxHeight));
        _imageOrigin = overflow > 1.001 ? PanAt(dx, dy) : default;
        // Crossing the cap can leave only a few pixels of internal pan.
        // Move the window by the residual, including for ordinary images.
        var moveBox = !keepPosition && (overflow <= 1.001 || anchor is not null);
        var shiftX = moveBox ? dx - _imageOrigin.X : 0;
        var shiftY = moveBox ? dy - _imageOrigin.Y : 0;

        _zoom = zoom;
        _overflow = overflow;
#if DEBUG
        var started = Stopwatch.GetTimestamp();
#endif
        ImageHost.MaxWidth = boxWidth;
        ImageHost.MaxHeight = boxHeight;
        if (width != Width || height != Height || shiftX != 0 || shiftY != 0)
        {
            var moved = ResizeAround(width, height, shiftX, shiftY);
            // 首次撑满工作区时系统会把外框往回挪。用实际位移补偿图内平移，
            // 否则光标下的点会跟着窗跳，尤其是在屏幕右下角。
            if (overflow > 1.001 && anchor is not null)
                _imageOrigin = PanAt(dx - moved.X, dy - moved.Y);
        }
#if DEBUG
        var resized = Stopwatch.GetTimestamp();
#endif
        ApplyImageTransform();
#if DEBUG
        NoteZoomCost(Stopwatch.GetElapsedTime(started, resized).TotalMilliseconds, Stopwatch.GetElapsedTime(resized).TotalMilliseconds);
#endif
    }

    /// <summary>一次缩放的开销：改尺寸、换变换各多久（Debug 探针量；发布构建里不存在）。</summary>
    partial void NoteZoomCost(double resizeMs, double transformMs);
    partial void NoteResizeStart();
    partial void NoteResizeEnd(int width, int height);

    /// <summary>换窗口大小（DIP），左上角挪 <paramref name="shiftX"/>/<paramref name="shiftY"/> DIP，再整个收进工作区。</summary>
    private Vector ResizeAround(double width, double height, double shiftX, double shiftY)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var old))
        {
            Width = width;
            Height = height;
            return default;
        }

        // 一次更新整窗矩形。分开写 Width、Height 再挪窗，会让分层窗口先后合成两种中间尺寸。
        var widthPx = Math.Min(_monitor.Work.Width, _monitor.PixelsX(width));
        var heightPx = Math.Min(_monitor.Work.Height, _monitor.PixelsY(height));
        var origin = new ScreenPoint(old.Left + (int)Math.Round(shiftX * _monitor.ScaleX),
            old.Top + (int)Math.Round(shiftY * _monitor.ScaleY));
        var (left, top) = _monitor.Clamp(origin, widthPx, heightPx);
        if (left != old.Left || top != old.Top || widthPx != old.Width || heightPx != old.Height)
        {
            NoteResizeStart();
            WindowRects.ResizeLayered(handle, left, top, widthPx, heightPx);
            NoteResizeEnd(widthPx, heightPx);
        }
        return new Vector((left - old.Left) / _monitor.ScaleX, (top - old.Top) / _monitor.ScaleY);
    }

    /// <summary>
    /// 双击缩成小方块（用户需求 2026-10-28）：整扇窗是 <see cref="PreviewImageZoom.SquareSide"/> 见方，图片铺满裁中间，
    /// 标题与教学行收起。再双击回到原图一比一；滚轮从小方块那么大接着缩放。
    /// </summary>
    private void EnterSquare()
    {
        CancelWheel();
        _zoomSettle?.Stop();
        _zoomingUntil = 0;
        _square = true;
        HeaderRow.Visibility = Visibility.Collapsed;
        TeachHost.Visibility = Visibility.Collapsed;
        ActionRow.Visibility = Visibility.Collapsed;
        Root.Padding = new Thickness(SquarePadding);
        var inner = PreviewImageZoom.SquareSide - 2 * SquarePadding;
        ImageHost.Stretch = Stretch.UniformToFill;
        ImageHost.ClipToBounds = true;
        ImageHost.Width = inner;
        ImageHost.Height = inner;
        ImageHost.MaxWidth = inner;
        ImageHost.MaxHeight = inner;
        _overflow = 1;
        _imageOrigin = new Point(0, 0);
        _zoom = inner / Math.Max(_natural.Width, _natural.Height);
        ResizeAround(PreviewImageZoom.SquareSide, PreviewImageZoom.SquareSide, 0, 0);
        ApplyImageTransform();
    }

    private const double SquarePadding = 4;

    /// <summary>出小方块：标题行、教学行、内边距、铺法都还原（钉没钉看 UpdatePinVisual）。</summary>
    private void LeaveSquare()
    {
        if (!_square)
        {
            return;
        }

        _square = false;
        HeaderRow.Visibility = Visibility.Visible;
        UpdatePinVisual();
        ActionRow.Visibility = Pinned ? Visibility.Visible : Visibility.Collapsed;
        TeachHost.Visibility = _shown is { } card && ShowsTeaching(card) && !Pinned ? Visibility.Visible : Visibility.Collapsed;
        Root.Padding = ReadingPadding;
        ImageHost.Stretch = _usesRegions ? Stretch.Fill : Stretch.Uniform;
        ImageHost.ClipToBounds = false;
        ImageHost.Width = double.NaN;
        ImageHost.Height = double.NaN;
    }

    /// <summary>
    /// 普通图片首次放大时换上原图。超长或大面积图片只加载受预算约束的概览；
    /// 停手后由可见区域的原始像素接替它（PreviewImageDetail）。
    /// </summary>
    private void LoadFullOriginal()
    {
        if (_shown is not { Kind: EntryKind.Image, OriginalPath: { Length: > 0 } path } card
            || _fullOriginalFor == card.Id)
        {
            return;
        }

        _fullOriginalFor = card.Id;
        var wanted = card.Id;
        var generation = _backfills.Epoch;
        var dispatcher = Dispatcher;

        var size = _usesRegions ? PreviewDetail.Overview(card.PixelWidth, card.PixelHeight) : (0, 0);

        System.Threading.Tasks.Task.Run(() =>
        {
            BitmapSource? full = null;
            try
            {
                full = File.Exists(path) ? Decode(new Uri(path), size) : null;
            }
            catch (Exception failure) when (
                failure is IOException or UnauthorizedAccessException
                or NotSupportedException or System.IO.FileFormatException)
            {
                // expected: 原图损坏或刚被清掉——放大照旧用面板里那张，只是没那么清楚。
            }

            if (full is null)
            {
                return;
            }

            dispatcher.BeginInvoke(() =>
            {
                if (_backfills.IsCurrent(generation) && CardId == wanted && IsVisible)
                {
                    ImageHost.Source = full;
                }
            });
        });
    }

    /// <summary>已经在为哪张卡解全尺寸原图（每张只解一次，换卡、取消钉住清零）。</summary>
    private long? _fullOriginalFor;

    // The retiring window stays visible during its fade. Its image must
    // no longer queue another resize or capture a new drag.
    private bool AcceptsImageInput => !_takingDown && _shown is { Kind: EntryKind.Image } && ImageHost.IsVisible;

    private void OnWorkbenchWheel(object sender, MouseWheelEventArgs e)
    {
        // 钉没钉都能缩放（用户需求 2026-10-28）：悬停的预览也是。
        if (!AcceptsImageInput) return;
        e.Handled = true;
        if (NextWheelZoom(e.Delta) is not { } zoom) return;
        // 光标锚点取图像内容坐标，不能用移动/缩放前缓存的事件位置。小方块里按中心。
        QueueWheel(zoom, _square ? null : LiveDrag.PositionIn(ImageHost, e));
    }

    private double? NextWheelZoom(int delta)
    {
        // 到边界后的滚轮惯性不应继续定位光标、重排计时器或让清晰图迟迟不能落位。
        if (_takingDown || delta == 0) return null;
        var from = _pendingWheel?.Zoom ?? _zoom;
        var zoom = PreviewImageZoom.Clamp(PreviewImageZoom.Step(from, delta), _natural.Width, _natural.Height, _fitZoom);
        return !_square && zoom == from ? null : zoom;
    }

    private void QueueWheel(double zoom, Point? position)
    {
        _pendingWheel = (zoom, position);

        // 一次调整尺寸可能耗去一整帧。允许同一帧内多格滚轮累积倍率，
        // 始终按第一次输入定时，不能让连续滚动把最后一次绘制无限推后。
        if (_wheelFrame is null)
        {
            _wheelFrame = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(16),
            };
            _wheelFrame.Tick += (_, _) =>
            {
                if (_pendingWheel is null && _overflow < 1 && Environment.TickCount64 < _shrinkAfter) return;
                FlushWheel(deferShrink: true);
            };
        }
        if (!_wheelFrame.IsEnabled) _wheelFrame.Start();
    }

    private (double Zoom, Point? Anchor)? _pendingWheel;
    private System.Windows.Threading.DispatcherTimer? _wheelFrame;
    private long _shrinkAfter;

    private void CancelWheel()
    {
        _wheelFrame?.Stop();
        _pendingWheel = null;
    }

    private void FlushWheel(bool deferShrink = false)
    {
        var pending = _pendingWheel;
        CancelWheel();
        if (!IsVisible) return;
        if (pending is not { } target || (!_square && target.Zoom == _zoom))
        {
            if (_overflow < 1) SetZoom(_zoom, anchor: null);
            return;
        }
        var wasSquare = _square;
        LeaveSquare();

        // 滚着的时候用 Linear 重采样，停手一拍再换回 HighQuality：框贴着图时每一格都要按新尺寸把整张原图重滤一遍。
        _zoomingUntil = Environment.TickCount64 + ZoomSettleMs;
        _zoomSettle ??= NewZoomSettle();
        _zoomSettle.Stop();
        _zoomSettle.Start();
        SetZoom(target.Zoom, target.Anchor, deferShrink && !wasSquare);
        if (_overflow < 1)
        {
            // 复用同一计时器。换卡和关窗的 CancelWheel 同时取消这次收框；
            // 鼠标按下则同步收框，拖动按最终几何计算。
            _shrinkAfter = Environment.TickCount64 + 40;
            _wheelFrame!.Start();
        }
    }

    private const int ZoomSettleMs = 150;

    /// <summary>滚轮缩放进行到什么时候（TickCount64）：此前用 Linear。</summary>
    private long _zoomingUntil;

    private System.Windows.Threading.DispatcherTimer? _zoomSettle;

    private System.Windows.Threading.DispatcherTimer NewZoomSettle()
    {
        var settle = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ZoomSettleMs + 10) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            ApplyImageTransform();
        };
        return settle;
    }

    private void OnWorkbenchPress(object sender, MouseButtonEventArgs e)
    {
        if (!AcceptsImageInput) return;

        FlushWheel();
        // 框内放大之后才有得拖：框贴着图时拖动没有意义，点击穿到下面去（钉住时就是拖窗）。
        if (_overflow > 1.001 && ImageHost.Parent is UIElement viewport)
        {
            _dragStart = LiveDrag.PositionIn(viewport, e);
            _imageDragging = ImageHost.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnWorkbenchMove(object sender, MouseEventArgs e)
    {
        if (!_imageDragging)
        {
            return;
        }

        // 平移增量与 origin 同在父空间，并且逐段累计——不更新起点的话每次移动
        // 都从按下点重算，放大状态下图会飞出去（票 29）。
        if (ImageHost.Parent is not UIElement viewport)
        {
            return;
        }

        var position = LiveDrag.PositionIn(viewport, e);
        PanImage(position - _dragStart);
        _dragStart = position;
        e.Handled = true;
    }

    private void PanImage(Vector delta)
    {
        _imageOrigin = new Point(
            PreviewImageZoom.ClampOrigin(_imageOrigin.X + delta.X, ImageHost.ActualWidth, _imageScaleTransform.ScaleX),
            PreviewImageZoom.ClampOrigin(_imageOrigin.Y + delta.Y, ImageHost.ActualHeight, _imageScaleTransform.ScaleY));
        ApplyImageTransform();
    }

    private void OnWorkbenchRelease(object sender, MouseButtonEventArgs e)
    {
        if (_imageDragging)
        {
            _imageDragging = false;
            ImageHost.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void OnWorkbenchDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 尊重系统双击时间与距离。三击只切换一次；两个独立的拖动不能拼成双击。
        if (e.ClickCount != 2 || !AcceptsImageInput
            || _natural.Width <= 0 || _natural.Height <= 0)
        {
            return;
        }

        // 小方块 ⇄ 原图一比一（用户需求 2026-10-28）：一个图像像素占一个屏幕像素，弹窗跟着长到那么大，
        // 屏幕装不下就停在上限、框内看一比一（拖动平移）。
        if (_square)
        {
            LeaveSquare();
            SetZoom(1.0, anchor: null);
        }
        else
        {
            EnterSquare();
        }

        _imageDragging = false;
        ImageHost.ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <summary>编辑框里按 Esc：退出编辑、留在只读展示（钉住不变——「用完即收」交给取消钉）。</summary>
    private void OnWorkbenchEditKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !Pinned || EditHost.Visibility != Visibility.Visible)
        {
            return;
        }

        // 钉住编辑后按 Esc 回到只读正文：大文本仍走分块视图，TextBody 保留全文。
        ShowTextBody(EditHost.Text, chunk: true);
        EditHost.Visibility = Visibility.Collapsed;
        TextHost.Visibility = Visibility.Visible;
        ResumeEdit.Visibility = Visibility.Visible;
        FocusWorkbench(ResumeEdit);
        e.Handled = true;
    }

    /// <summary>钉住后整窗可拖：按在空白或未放大的图片上即拖窗（编辑框、芯片、
    /// 滚动条、放大后的图片平移各归各）。松手即停。</summary>
    private void OnWorkbenchDragWindow(object sender, MouseButtonEventArgs e)
    {
        if (!Pinned || e.Handled)
        {
            return;
        }

        if (e.OriginalSource is System.Windows.Controls.TextBox
            or System.Windows.Controls.Primitives.ButtonBase
            or System.Windows.Controls.Primitives.ScrollBar)
        {
            return;
        }

        if (LiveDrag.Begin(this, e, () => _band, FinishWorkbenchDrag))
        {
            e.Handled = true;
        }
    }

    private void OnMouseEnter(object sender, MouseEventArgs e) => PointerRestingOnPanel?.Invoke();

    private void OnMouseLeave(object sender, MouseEventArgs e) => PointerLeftPanel?.Invoke();

    // --- sizing -------------------------------------------------------------------

    /// <summary>图片面板此刻的上限（DIP）：按预览所在屏的工作区放宽，见 <see cref="PreviewSizing.ImageBounds"/>。</summary>
    internal (double Width, double Height) ImageBounds { get; private set; } = (PreviewSizing.MaxWidth, PreviewSizing.MaxHeight);

    /// <summary>图片所在屏的缩放：双击一比一按它换算。</summary>
    private double _deviceScale = 1.0;

    private (double Width, double Height)? UpdateImageMetrics(BarCard card, double deviceScale)
    {
        var display = PreviewSizing.ImageDisplay(card.PixelWidth, card.PixelHeight, deviceScale, ImageBounds);
        _deviceScale = deviceScale;
        var device = Math.Max(1.0, deviceScale);
        _natural = card.PixelWidth > 0 && card.PixelHeight > 0
            ? (card.PixelWidth / device, card.PixelHeight / device) : (0, 0);
        _fitZoom = display is { } fitted && _natural.Width > 0
            ? Math.Max(fitted.Width, fitted.Height) / Math.Max(_natural.Width, _natural.Height) : 1;
        return display;
    }

    /// <summary>
    /// The panel's final size, from <see cref="PreviewSizing"/> with the
    /// caller-measured text numbers. Images hand in their stored pixels; files
    /// their row count. The teach row rides under every kind: it adds its one
    /// line of fixed height, and a panel narrower than the row widens to fit
    /// it (never past MaxWidth) — so the row neither wraps nor clips, and the
    /// estimate can never come out short again (the 2026-10-05 clipped row).
    /// Images also take the screen's scale: one image pixel to one screen pixel at most.
    /// </summary>
    private (double Width, double Height) Measure(BarCard card, double deviceScale)
    {
        var lineHeight = ThemeManager.Content.ContentLine;

        var size = card.Kind switch
        {
            EntryKind.Image => PreviewSizing.ForImage(card.PixelWidth, card.PixelHeight, deviceScale, ImageBounds),
            EntryKind.Files => PreviewSizing.ForFiles(card.Files.Count, FileRowHeight),
            _ => TextSize(card, lineHeight),
        };

        if (ShowsTeaching(card))
        {
            // 只加宽、不收窄：图片面板本身可以比 MaxWidth 宽（按屏放宽），教学行不该把它压回去。
            var width = Math.Max(
                size.Width,
                Math.Min(PreviewSizing.MaxWidth, TeachRowWidth(card.Teaching) + PreviewSizing.ChromeHorizontal));
            size = (width, size.Height + TeachRowHeight);
        }

        return size;
    }

    private static bool ShowsTeaching(BarCard card) => card.ShowToolTip && card.Teaching.Count > 0;

    /// <summary>
    /// The teach row's height: 10 margin above the divider + 1 divider + 8
    /// padding + one 18 DIP key-cap line. A constant, because the row never
    /// wraps — <see cref="Measure"/> widens the panel instead.
    /// </summary>
    private const double TeachRowHeight = 10 + 1 + 8 + 18;

    /// <summary>
    /// The row's natural width, worked out like the text is: per step a cap
    /// (its label plus 5 + 5 padding, at least 18 wide), 5 to the action, the
    /// action, 14 to the next step. The arithmetic measures the regular face;
    /// the caps are SemiBold, a hair wider — 2 DIP per cap covers it.
    /// </summary>
    private static double TeachRowWidth(IReadOnlyList<TeachStep> steps)
    {
        var width = 0.0;
        foreach (var step in steps)
        {
            var cap = Formatted(step.Key, DesignTokens.TypeKeyCap, constrain: PreviewSizing.MaxWidth).Width;
            var action = Formatted(step.Action, DesignTokens.TypeCaption, constrain: PreviewSizing.MaxWidth).Width;
            width += Math.Max(18, cap + 10 + 2) + 5 + action + 14;
        }

        return width;
    }

    internal (double Width, double Height) TextSize(BarCard card, double lineHeight)
    {
        var box = PreviewSizing.MaxWidth - PreviewSizing.ChromeHorizontal;
        var size = ThemeManager.Content.Content;

        // 面板高度在 MaxHeight 封顶（约 17 行），超出的行算出来也会被 previewSizing
        // 截掉：把行数封顶到「刚过封顶高度」的那一行，超长文本的测量从秒级降到
        // 亚毫秒，最终尺寸与整篇测量一致（短文本行数未到上限，不受影响）。
        // 只对走分块视图的大文本封顶：≤ ThresholdChars 的短/中文本仍整篇测量，
        // 宽度（由最宽行决定）与原来逐像素一致。
        var maxLines = TextChunks.NeedsChunking(card.Text)
            ? MeasuredLineCap(size, box, lineHeight)
            : (int?)null;
        var formatted = Formatted(
            card.Text,
            size,
            constrain: box,
            maxLines: maxLines);
        var lineCount = (int)Math.Ceiling(formatted.Height / lineHeight);
        var textWidth = Math.Min(formatted.Width, box);

        return PreviewSizing.ForText(lineCount, textWidth, lineHeight);
    }

    /// <summary>
    /// 测量用的行数上限：够到面板高度封顶再多一行。FormattedText 的行高是字体的
    /// 自然行高（BlockLineHeight 排版时是 Line.Content，比自然行高大约 30%），
    /// 因此按自然行高换算——否则封顶行数偏少，超长文本会算成不到封顶高度。
    /// 中文、拉丁与 emoji 的自然行高一致，用「中\n中」两行探针即可。
    /// </summary>
    private static int MeasuredLineCap(double size, double box, double lineHeight)
    {
        var natural = Formatted("中\n中", size, constrain: box).Height / 2;
        var line = natural > 0 ? natural : lineHeight;
        return Math.Max(1, (int)Math.Ceiling((PreviewSizing.MaxHeight - PreviewSizing.ChromeVertical) / line) + 1);
    }

    /// <summary>One file row: a line and its breathing room, in the mono-content size of the 内容字号 in force.</summary>
    private static double FileRowHeight => ThemeManager.Content.MonoLine;

    /// <summary>
    /// Measures wrapped text with the real font. This is the "worked out, not
    /// laid out" half of the size rule: no control is created, nothing is
    /// shown, the arithmetic just runs.
    /// </summary>
    private static FormattedText Formatted(string text, double size, double constrain, int? maxLines = null)
    {
        var typeface = UiTypeface;

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            Brushes.Transparent,
            pixelsPerDip: 1.0)
        {
            MaxTextWidth = constrain,
        };
        if (maxLines is { } lines)
        {
            formatted.MaxLineCount = lines;
        }

        return formatted;
    }

    private static readonly Typeface UiTypeface = new(DesignTokens.FamilyUi);

    // --- content -------------------------------------------------------------------

    internal void Fill(BarCard card, double deviceScale)
    {
        // 悬停切换可以直接重用同一扇窗，未必先走 TakeDown。小方块和大图都不能留给下一条。
        CancelWheel();
        _zoomSettle?.Stop();
        _zoomingUntil = 0;
        CancelDetail();
        _usesRegions = card.Kind == EntryKind.Image && PreviewDetail.NeedsRegion(card.PixelWidth, card.PixelHeight);
        LeaveSquare();
        ImageHost.Stretch = _usesRegions ? Stretch.Fill : Stretch.Uniform;
        ImageHost.Source = null;
        // The card's label already carries an image's pixel size ("图片 ·
        // 800×500"); appending it here again printed it twice. An image whose
        // original is gone (cleared by the retention period, say) can only
        // show its 240-pixel thumbnail: the header says so, rather than
        // leaving the blur unexplained. The flag comes from the shared
        // FileExistenceCache (O-36): unknown renders as alive and the
        // background check in LoadOriginalBehind corrects the header.
        ShowKindText(card);
        WhenText.Text = card.WhenText;

        TextHost.Visibility = card.Kind == EntryKind.Text ? Visibility.Visible : Visibility.Collapsed;
        ImageHost.Visibility = card.Kind == EntryKind.Image ? Visibility.Visible : Visibility.Collapsed;
        FilesHost.Visibility = card.Kind == EntryKind.Files ? Visibility.Visible : Visibility.Collapsed;

        ShowTextBody(card.Text, chunk: card.Kind == EntryKind.Text);
        FilesBody.Children.Clear();
        _fileRows.Clear();

        // 教学行（2026-10-05 迁入，同日改为键帽 + 短动作）：气泡退役后的唯一
        // 教学位，由 bar.card-tooltips 决定显隐——设置关掉就是一点提示都不剩。
        TeachRow.ItemsSource = card.Teaching;
        // 钉着只留正文：教学行不回来（同卡刷新路径会重算这行）。
        TeachHost.Visibility = ShowsTeaching(card) && !Pinned ? Visibility.Visible : Visibility.Collapsed;

        if (card.Kind == EntryKind.Image)
        {
            // One box for both pictures: the thumbnail and the original fill
            // exactly the same rectangle, so the upgrade never shifts a pixel.
            // The box is the image at one image pixel per screen pixel at most.
            var display = UpdateImageMetrics(card, deviceScale);
            ImageHost.MaxWidth = display?.Width ?? double.PositiveInfinity;
            ImageHost.MaxHeight = display?.Height ?? double.PositiveInfinity;

            // 缩放从「塞进面板的那一档」开始；没有尺寸的旧行不缩放（_natural 为 0）。
            _zoom = _fitZoom;
            _overflow = 1;
            _imageOrigin = new Point(0, 0);
            ApplyImageTransform();

            // Decoded to exactly the screen pixels the box covers, both sides —
            // one bitmap pixel per screen pixel, edges flush with the box. A row
            // without a stored size decodes by width alone (height 0: keep shape).
            var decode = display is { } box
                ? PreviewSizing.DecodeSize(card.PixelWidth, card.PixelHeight, box, deviceScale)
                : (PreviewSizing.DecodeWidth(0, Width - PreviewSizing.ChromeHorizontal, deviceScale), 0);

            if (card.OriginalPath is { Length: > 0 } path && KeptOriginal(path, decode) is { } kept)
            {
                // Seen moments ago (Space let go and pressed again, a step
                // back up the list): sharp at once, no thumbnail in between.
                ImageHost.Source = kept;
            }
            else
            {
                // The thumbnail first — it is already decoded, and it is the
                // database's forever promise — with the original upgrading it
                // from a background decode when it lands (O-36).
                ImageHost.Source = card.Thumbnail;
                LoadOriginalBehind(card, decode);
            }
        }

        if (card.Kind == EntryKind.Files)
        {
            // Every path, not the card's clamp: "which file was that" is
            // answered by the list, and a path that no longer exists says so
            // here the same way the card does there. Verdicts come from the
            // cache; the probes for paths nobody has a fresh verdict on run
            // behind the paint and restyle the rows they answer for.
            var paths = new FileStatusBatch(_fileProbe);
            foreach (var path in card.Files)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
                var file = new FileRow(path, paths.Read(path), _fileIcons);

                var icon = new Image
                {
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Focusable = false,
                };
                icon.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding(nameof(FileRow.Icon)) { Source = file });
                RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
                row.Children.Add(icon);

                var name = new TextBlock
                {
                    Text = path,
                    FontSize = ThemeManager.Content.Mono,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                DressRow(name, file.Dead);

                row.Children.Add(name);
                FilesBody.Children.Add(row);
                _fileRows.Add((file, name));
            }

            paths.Resolve(Dispatcher, _backfills, results =>
            {
                foreach (var (file, name) in _fileRows)
                {
                    if (!results.TryGetValue(file.FullPath, out var verdict)) continue;
                    file.Update(verdict);
                    DressRow(name, file.Dead);
                }
            });
        }
    }

    private static void DressRow(TextBlock name, bool dead)
    {
        name.SetResourceReference(TextBlock.ForegroundProperty,
            dead ? "Brush.TextTertiary" : "Brush.Text");
        name.TextDecorations = dead ? System.Windows.TextDecorations.Strikethrough : null;
        name.ToolTip = dead ? "路径不存在" : null;
    }

    /// <summary>
    /// 把文本放进只读正文：短文本仍走原来的整篇 <see cref="TextBody"/>；
    /// 大文本（<see cref="TextChunks.NeedsChunking"/>）改走 <see cref="ChunkedBody"/>
    /// 分块虚拟化，<see cref="TextBody"/> 文本仍是全文但折叠（不参与布局），
    /// 以保住探针断言（TextBody.Text == card.Text）与复制/编辑语义。
    /// </summary>
    internal void ShowTextBody(string text, bool chunk)
    {
        TextBody.Text = text;
        if (chunk && TextChunks.NeedsChunking(text))
        {
            TextBody.Visibility = Visibility.Collapsed;
            TextScroller.Visibility = Visibility.Collapsed;
            ChunkedBody.Show(TextChunks.Display(text));
            ChunkedBody.Visibility = Visibility.Visible;
            return;
        }

        ChunkedBody.Clear();
        ChunkedBody.Visibility = Visibility.Collapsed;
        TextScroller.Visibility = Visibility.Visible;
        TextBody.Visibility = Visibility.Visible;
    }

    /// <summary>隐藏/换卡时释放正文：清空分块并让 TextBody 回到可见的空闲态（ProbeBodyReleased 要求 TextBody.Text 为空）。</summary>
    internal void ReleaseTextBody()
    {
        TextBody.Text = string.Empty;
        ChunkedBody.Clear();
        ChunkedBody.Visibility = Visibility.Collapsed;
        TextScroller.Visibility = Visibility.Visible;
        TextBody.Visibility = Visibility.Visible;
    }

    /// <summary>Header label for the shown card, including the missing-original note.</summary>
    internal static string KindHeader(BarCard card)
        => card.Kind == EntryKind.Image && !card.HasOriginal
            ? card.KindText + " · 原图已不在，这是缩略图"
            : card.KindText;

    private void ShowKindText(BarCard card) => KindText.Text = KindHeader(card);

    /// <summary>Lands a background existence verdict on the shown card and its header.</summary>
    internal void ApplyOriginalVerdict(BarCard card, bool exists)
    {
        card.HasOriginal = exists;
        ShowKindText(card);
    }

    /// <summary>
    /// Originals decoded moments ago, newest first, by path and decode size.
    /// A few only — each is up to a few megabytes — enough for Space let go
    /// and pressed again, or a step back up the list, to be sharp at once.
    /// </summary>
    private readonly List<(string Path, (int Width, int Height) Size, BitmapSource Image)> _originals = [];

    private const int OriginalsKept = 4;

    /// <summary>Bumped by <see cref="ReleaseOriginals"/> so a decode that was still in flight cannot repopulate the cache.</summary>
    private int _originalsReleased;

    private BitmapSource? KeptOriginal(string path, (int Width, int Height) size)
    {
        var index = _originals.FindIndex(kept => kept.Size == size && kept.Path == path);
        if (index < 0)
        {
            return null;
        }

        var kept = _originals[index];
        _originals.RemoveAt(index);
        _originals.Insert(0, kept);
        return kept.Image;
    }

    internal void KeepOriginal(string path, (int Width, int Height) size, BitmapSource image)
    {
        _originals.RemoveAll(kept => kept.Size == size && kept.Path == path);
        _originals.Insert(0, (path, size, image));
        if (_originals.Count > OriginalsKept)
        {
            _originals.RemoveRange(OriginalsKept, _originals.Count - OriginalsKept);
        }
    }

    /// <summary>How many decoded originals the cache holds (test seam; the probes read <c>ProbeOriginalsCount</c>).</summary>
    internal int OriginalsCount => _originals.Count;

    /// <summary>Whether a picture source is currently assigned (test seam for release behaviour).</summary>
    internal bool HasImageSource => ImageHost.Source is not null;

    /// <summary>
    /// Drops the decoded originals. Called when the host goes lightweight (bar
    /// hidden) and when the panel closes: these are the largest objects the
    /// preview keeps, and the lightweight promise is that hiding releases
    /// them. Deliberately not called from <see cref="TakeDown"/> — Space let go
    /// and pressed again (or stepping back up the list) stays sharp at once.
    /// </summary>
    internal void ReleaseOriginals()
    {
        _originals.Clear();
        _originalsReleased++;
        if (!IsVisible)
        {
            ImageHost.Source = null;
        }
    }

    /// <summary>
    /// The original at full fidelity, decoded at the screen pixels the panel
    /// shows it with, on the thread pool (O-36) — the file read is disk
    /// latency, an offline network original is an SMB timeout, and neither
    /// belongs on the thread that draws. The width used to be the box's DIP
    /// width: on a 150% screen that is two thirds of the pixels shown, and
    /// the preview came out soft (用户实录 2026-10-09). The upgrade lands only
    /// if the panel still shows the card it was decoded for; the thumbnail it
    /// would replace is the database's forever promise either way.
    /// </summary>
    private void LoadOriginalBehind(BarCard card, (int Width, int Height) decode)
    {
        if (card.OriginalPath is not { Length: > 0 } path)
        {
            return;
        }

        // A fresh verdict already says the original is gone (retention runs
        // once; the path never comes back): skip the redundant disk probe and
        // show the header note right away.
        if (_fileProbe.Lookup(path) is { Exists: false })
        {
            ApplyOriginalVerdict(card, exists: false);
            return;
        }

        var wanted = card.Id;
        var generation = _backfills.Epoch;
        var released = _originalsReleased;
        var dispatcher = Dispatcher;

        System.Threading.Tasks.Task.Run(() =>
        {
            var file = File.Exists(path);
            _fileProbe.Record(path, file, isDirectory: false);

            // The verdict lands on the card and the header: a missing original
            // gets the explanation, a stale cached miss is corrected.
            dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_shown, card))
                {
                    return;
                }

                ApplyOriginalVerdict(card, file);
            });

            if (!file)
            {
                return;
            }

            BitmapSource? original = null;
            try
            {
                original = Decode(new Uri(path), decode);
            }
            catch (Exception failure) when (
                failure is IOException or UnauthorizedAccessException
                or NotSupportedException or System.IO.FileFormatException)
            {
                // expected: 原图损坏或截断——缩略图继续当值，它是数据库
                // 永远守住的承诺。
            }

            if (original is null)
            {
                return;
            }

            dispatcher.BeginInvoke(() =>
            {
                // Kept even when the panel has moved on: coming back to this
                // card is exactly when it pays. Not kept after a release
                // (lightweight hide / close): that would undo the memory drop.
                if (released == _originalsReleased)
                {
                    KeepOriginal(path, decode, original);
                }

                // 快速滚轮时，全尺寸解码可能先于适应框解码完成。迟到的小图只入缓存，不盖掉清晰原图。
                if (_backfills.IsCurrent(generation) && CardId == wanted
                    && !(_fullOriginalFor == wanted && ImageHost.Source is BitmapSource shown
                        && (shown.PixelWidth > original.PixelWidth || shown.PixelHeight > original.PixelHeight)))
                {
                    ImageHost.Source = original;
                    if (_usesRegions && _zoom > _fitZoom) ApplyImageTransform();
                }
            });
        });
    }

    /// <summary>Decodes at a pixel size; a height of 0 keeps the picture's shape from the width.</summary>
    private static BitmapSource Decode(Uri source, (int Width, int Height) size)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = size.Width;
        if (size.Height > 0)
        {
            image.DecodePixelHeight = size.Height;
        }

        image.UriSource = source;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
