#if DEBUG
using System.Windows;
using System.Windows.Input;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// 预览窗的探针钩子（钉住、工作台、缩放与整窗拖动的读数与驱动）：只在调试构建存在，产品路径从不调用。
/// </summary>
internal partial class PreviewWindow
{
    internal void ProbeClickPin() =>
        PinButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    internal bool ProbePinned => Pinned;

    internal bool ProbeBodyReleased => !IsVisible && _shown is null && CardId == 0
        && FilesBody.Children.Count == 0 && _fileRows.Count == 0 && ImageHost.Source is null
        && TextBody.Text.Length == 0 && EditHost.Text.Length == 0;

    internal bool ProbeMetaVisible => WhenText.IsVisible || KindText.IsVisible;

    internal bool ProbeTeachVisible => TeachHost.IsVisible;

    // --- 探针（测试方案 2026-10-20；勿在产品路径调用）--------------------------------
    // 跨显残留 / 草稿 / 芯片 / 缩放的读数与驱动。日志只收 ASCII：中文条目只记布尔与长度。

    /// <summary>图钉此刻的视觉状态（强制收起跳过 UpdatePinVisual 的证据读数）。
    /// 读 Visibility 而非 IsVisible：收起后的窗上后者恒假，读不出残留。</summary>
    internal string ProbePinGlyph => PinGlyphFull.Visibility == Visibility.Visible ? "full" : "empty";

    /// <summary>元信息行两半的可见性（Fill 从不恢复它们——串台证据）。</summary>
    internal bool ProbeWhenVisible => WhenText.IsVisible;

    internal bool ProbeKindVisible => KindText.IsVisible;

    /// <summary>编辑框是否可见（与只读正文叠印的另一半）。</summary>
    internal bool ProbeEditHostVisible => EditHost.Visibility == Visibility.Visible;

    internal bool ProbeTextHostVisible => TextHost.IsVisible;

    internal bool ProbeActionRowVisible => ActionRow.IsVisible;

    internal bool ProbeDiscardVisible => DiscardChoice.IsVisible;

    internal void ProbeConfirmDiscard() =>
        DiscardDraft.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    internal bool ProbeCanResumeDraft(string text)
    {
        ProbeSetDraft(text);
        ProbeEscapeInEdit();
        var visible = ResumeEdit.IsVisible && TextBody.Text == text && WorkbenchText() == text;
        ResumeEdit.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        ProbeClickPin();
        var blocked = IsVisible && IsPinned && ProbeDiscardVisible;
        KeepDraft.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        return visible && blocked && !ProbeDiscardVisible && EditHost.IsVisible && EditHost.Text == text;
    }

    internal int ProbeChipCount => ActionRow.Items.Count;

    /// <summary>动作行的动作名串（如 copy,save-as-new——每形态芯片表与残留的读数）。</summary>
    internal string ProbeChipActions
        => string.Join(",", ActionRow.Items.OfType<WorkbenchChip>().Select(chip => chip.Action));

    internal bool ProbeDraftTextIs(string expected) => EditHost.Text == expected;

    internal int ProbeDraftTextLength => EditHost.Text.Length;

    internal void ProbeSetDraft(string text) => EditHost.Text = text;

    /// <summary>按动作名点一枚芯片（真实 Click 路由——遗留芯片误触发、handler 累积都走它）。</summary>
    internal bool ProbeChipClick(string action)
    {
        foreach (var chip in ActionRow.Items.OfType<WorkbenchChip>().Where(item => item.Action == action))
        {
            if (ActionRow.ItemContainerGenerator.ContainerFromItem(chip) is FrameworkElement { } container
                && Tree.FindDescendant<System.Windows.Controls.Button>(container) is { IsVisible: true, IsEnabled: true, ActualHeight: > 0 } button)
            {
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                return true;
            }
        }

        return false;
    }

    private readonly List<(double Resize, double Transform)> _zoomCosts = [];

    internal WheelTimeline? ProbeTimeline { get; set; }

    partial void NoteResizeStart() => ProbeTimeline?.ResizeStarted();
    partial void NoteResizeEnd(int width, int height) => ProbeTimeline?.ResizeFinished(width, height);

    partial void NoteZoomCost(double resizeMs, double transformMs)
    {
        _zoomCosts.Add((resizeMs, transformMs));
        // Only a committed layout counts. The pending target can already
        // be clamped while the last resize or deferred shrink is outstanding.
        if (ProbeTimeline is { } trace && _pendingWheel is null && _overflow >= 1
            && NextWheelZoom(trace.Delta) is null) trace.ReachedEdge();
    }

    /// <summary>缩放开销的读数：次数、改尺寸的平均/最大、换变换的最大（毫秒）。</summary>
    internal string ProbeZoomCosts()
    {
        var line = _zoomCosts.Count == 0
            ? "n=0"
            : FormattableString.Invariant(
                $"n={_zoomCosts.Count}|resizeAvg={_zoomCosts.Average(c => c.Resize):F1}|resizeMax={_zoomCosts.Max(c => c.Resize):F1}|transformMax={_zoomCosts.Max(c => c.Transform):F1}");
        _zoomCosts.Clear();
        return line;
    }

    /// <summary>此刻的缩放，以打开时「塞进面板的那一档」为 1。</summary>
    internal double ProbeScale => _fitZoom > 0 ? _zoom / _fitZoom : 1;

    /// <summary>框内还要放大的倍数（框停在上限之后才大于 1）。</summary>
    internal double ProbeOverflow => _overflow;

    internal bool ProbeWheelIdle => _pendingWheel is null && _wheelFrame is not { IsEnabled: true } && _overflow >= 1;

    internal async Task<string> ProbeDismissingImage()
    {
        // Run at the same point with or without Windows animations: the old
        // card is already retired, but WPF still has a visible HWND.
        var wheel = false;
        var square = false;
        Task? click = null;
        void Ended()
        {
            if (!_takingDown || !IsVisible) return;
            // Route through the registered WPF handler. Rejection must
            // happen before the window asks for a pointer position.
            ProbeWheel(120);
            ProbeLocalWheel(ProbeBoxCenterOnScreen, 120);
            wheel = !ProbeWheelIdle;
            click = ProbeDoubleClickAsync(localInput: true);
            square = _square;
        }
        TemporaryPreviewEnded += Ended;
        try
        {
            TakeDown();
            if (click is null) return "missing=True";
            await click;
            await ExpressionFlow.Wait(() => !IsVisible);
            return $"wheel={wheel}|square={square}|released={ProbeBodyReleased && ProbeWheelIdle && !_square}";
        }
        finally { TemporaryPreviewEnded -= Ended; }
    }

    internal bool ProbeSquare => _square;

    /// <summary>窗口此刻的 DIP 尺寸。</summary>
    internal string ProbeWindowSize => FormattableString.Invariant($"{Width:F1}x{Height:F1}");

    internal string ProbeOrigin => FormattableString.Invariant($"{_imageOrigin.X:F3};{_imageOrigin.Y:F3}");

    /// <summary>当前图源的像素尺寸（等原图落位的轮询读数）。</summary>
    internal string ProbeImagePixelSize => ImageHost.Source is { } source
        ? FormattableString.Invariant($"{(int)Math.Round(source.Width)}x{(int)Math.Round(source.Height)}")
        : "none";

    internal int ProbeOriginalsCount => _originals.Count;

    /// <summary>当前图源真正的像素数（ProbeImagePixelSize 读的是 DIP 尺寸，随图里的 DPI 变）。</summary>
    internal string ProbeSourcePixels => ImageHost.Source is System.Windows.Media.Imaging.BitmapSource bitmap
        ? FormattableString.Invariant($"{bitmap.PixelWidth}x{bitmap.PixelHeight}")
        : "none";

    /// <summary>此刻适应框下放大到一比一要的倍数（双击该落到的位置）。</summary>
    internal double ProbeActualSizeScale => _fitZoom > 0 ? 1 / _fitZoom : 1;

    // 两个角分别读屏幕物理坐标，不用 _zoom 或布局公式替自己证明 1:1。
    internal (double Width, double Height) ProbeDisplayedPixels()
    {
        var from = ImageHost.PointToScreen(new Point(0, 0));
        var to = ImageHost.PointToScreen(new Point(ImageHost.ActualWidth, ImageHost.ActualHeight));
        return (Math.Abs(to.X - from.X), Math.Abs(to.Y - from.Y));
    }

    /// <summary>图片内容坐标系的中心（驱动滚轮/拖拽用的落点）。</summary>
    internal Point ProbeImageCenter => new(ImageHost.ActualWidth / 2, ImageHost.ActualHeight / 2);

    /// <summary>图片中心换算到屏幕物理像素（锚点漂移用的固定屏幕点）。</summary>
    internal Point ProbeImageCenterOnScreen => ImageHost.PointToScreen(ProbeImageCenter);

    /// <summary>
    /// 通过屏幕上实际渲染的两个角反算光标处的原图位置（DIP），独立于事件的局部坐标和缩放算术。
    /// </summary>
    internal string ProbeLocalUnderCursor
    {
        get
        {
            var at = ScreenGeometry.CursorPosition();
            return ProbeLocalAt(new Point(at.X, at.Y));
        }
    }

    internal string ProbeLocalAt(Point at)
    {
        var start = ImageHost.PointToScreen(new Point(0, 0));
        var (width, height) = ProbeDisplayedPixels();
        return FormattableString.Invariant($"{(at.X - start.X) / width * _natural.Width:F3};{(at.Y - start.Y) / height * _natural.Height:F3}");
    }

    // A private screen point, never a system cursor move or capture.
    internal void ProbeLocalWheel(Point at, int delta)
    {
        if (NextWheelZoom(delta) is { } zoom)
            QueueWheel(zoom, _square ? null : ImageHost.PointFromScreen(at));
    }

    internal void ProbeLocalPan(double dx, double dy)
    {
        if (_overflow > 1.001) PanImage(new Vector(dx, dy));
    }

    internal void ProbeWheel(int delta)
        => ImageHost.RaiseEvent(new MouseWheelEventArgs(
            InputManager.Current.PrimaryMouseDevice, Environment.TickCount, delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
        });

    internal async Task<bool> ProbeWheelAtAsync(double x, double y, int delta)
    {
        if (!ProbeCursorTo(x, y))
        {
            return false;
        }

        await ProbePumpAsync();
        ProbeWheel(delta);
        return true;
    }

    internal async Task<bool> ProbePressAtAsync(double x, double y)
    {
        if (!ProbeCursorTo(x, y))
        {
            return false;
        }

        await ProbePumpAsync();
        this.RaiseEvent(new MouseButtonEventArgs(
            InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent,
        });
        return true;
    }

    internal async Task<bool> ProbeMoveToAsync(double x, double y)
    {
        if (!ProbeCursorTo(x, y))
        {
            return false;
        }

        await ProbePumpAsync();
        this.RaiseEvent(new MouseEventArgs(
            InputManager.Current.PrimaryMouseDevice, Environment.TickCount)
        {
            RoutedEvent = UIElement.MouseMoveEvent,
        });
        return true;
    }

    internal async Task ProbeReleaseAsync()
    {
        await ProbePumpAsync();
        this.RaiseEvent(new MouseButtonEventArgs(
            InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent,
        });
    }

    /// <summary>
    /// 双击动作只看系统提供的 ClickCount，不依赖真实光标位置。每次按下都要配对抬起，
    /// 否则遗留的捕获会影响下一行的拖动。
    /// </summary>
    internal async Task ProbeDoubleClickAsync(bool localInput = false)
    {
        if (!localInput)
        {
            this.RaiseEvent(new MouseButtonEventArgs(
                InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
            });
            await ProbeReleaseAsync();
        }
        var second = new MouseButtonEventArgs(
            InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonDownEvent,
        };
        typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!
            .GetSetMethod(nonPublic: true)!.Invoke(second, [2]);
        this.RaiseEvent(second);
        await ProbeReleaseAsync();
    }

    internal string ProbeDragState()
    {
        var at = Mouse.GetPosition(this);
        var physical = ScreenGeometry.CursorPosition();
        return FormattableString.Invariant($"{at.X:F0};{at.Y:F0};{IsMouseCaptured};{_imageDragging};{physical.X};{physical.Y}");
    }

    /// <summary>图片框可见区域的中心，换到屏幕物理像素（不经 RenderTransform：放大后内容中心早已跑出框外）。</summary>
    internal Point ProbeBoxCenterOnScreen
        => ImageHost.Parent is UIElement parent
            ? parent.PointToScreen(new Point(0, 0) + System.Windows.Media.VisualTreeHelper.GetOffset(ImageHost)
                + new Vector(ImageHost.ActualWidth / 2, ImageHost.ActualHeight / 2))
            : ImageHost.PointToScreen(ProbeImageCenter);

    // 平移时内容跟着手动，不能用上一次的图像坐标再叠加累计距离。
    internal Point ProbeViewportPoint(int offsetX, int offsetY)
        => ImageHost.PointFromScreen(ProbeBoxCenterOnScreen + new Vector(offsetX, offsetY));

    /// <summary>编辑框里按 Esc（今日无 KeyDown 处理——「Esc 退出编辑」缺失的忠实复现）。</summary>
    internal void ProbeEscapeInEdit()
        => EditHost.RaiseEvent(new KeyEventArgs(
            InputManager.Current.PrimaryKeyboardDevice,
            PresentationSource.FromVisual(EditHost), Environment.TickCount, Key.Escape)
        {
            RoutedEvent = UIElement.KeyDownEvent,
        });

    /// <summary>把真光标挪到图片内容坐标 (x, y) 的屏幕点（合成事件读的是真实光标位置）。</summary>
    private bool ProbeCursorTo(double x, double y)
    {
        var screen = ImageHost.PointToScreen(new Point(x, y));
        return ProbeCursorToScreen(screen.X, screen.Y);
    }

    internal int ProbeCursorError { get; private set; }

    internal bool ProbeCursorToScreen(double x, double y)
    {
        var success = BarWindow.SetCursorPos((int)Math.Round(x), (int)Math.Round(y));
        ProbeCursorError = success ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        return success;
    }

    /// <summary>窗口当前物理位置（整窗拖动的读数）。</summary>
    internal string ProbeWindowXY
        => WindowRects.TryGet(new System.Windows.Interop.WindowInteropHelper(this).Handle, out var rect)
            ? FormattableString.Invariant($"{rect.Left};{rect.Top}")
            : "none";

    internal static async Task ProbePumpAsync()
    {
        for (var round = 0; round < 4; round++)
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
        }

        await Task.Delay(30);
    }

    internal void ProbeLocalMove()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var before)) throw new InvalidOperationException();
        var work = _monitor.Work;
        var dx = before.Right + 60 <= work.Right ? 60 : -60;
        var dy = before.Bottom + 40 <= work.Bottom ? 40 : -40;
        var target = _monitor.Clamp(new(before.Left + dx, before.Top + dy), before.Width, before.Height);
        TransientWindow.MoveTo(handle, target, _band);
        FinishWorkbenchDrag(true);
    }

    // Move only the isolated preview. Test points are fractions of the
    // image as laid out by WPF, never the desktop pointer.
    internal Point ProbeCornerAnchor(bool bottomRight)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (!WindowRects.TryGet(handle, out var bounds)) throw new InvalidOperationException();
        var work = _monitor.Work;
        var target = bottomRight
            ? new ScreenPoint(work.Right - bounds.Width, work.Bottom - bounds.Height)
            : new ScreenPoint(work.Left, work.Top);
        TransientWindow.MoveTo(handle, target, _band);
        var fraction = bottomRight ? 0.35 : 0.65;
        return ImageHost.PointToScreen(new Point(ImageHost.ActualWidth * fraction, ImageHost.ActualHeight * fraction));
    }

    internal bool ProbeInsideWorkArea()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var work = _monitor.Work;
        return WindowRects.TryGet(handle, out var bounds) && bounds.Left >= work.Left && bounds.Top >= work.Top
            && bounds.Right <= work.Right && bounds.Bottom <= work.Bottom;
    }
}
#endif
