#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 探针命令 preview-workbench / preview-anchor / preview-zoom-perf / preview-decode-cost /
/// preview-churn 的管理窗编排（用户实录 2026-10-20：预览弹窗新旧内容叠显、跨条串台、图片
/// 缩放卡顿——测试方案的复现与测量段）。判断在应用里做完，日志只收 ASCII；不碰真剪贴板：
/// 动作矩阵里只点 save-as-new（只写探针自己的库）与 copy-image（对没有原图文件的条目
/// 是无操作）。桌面版工作台、锚点和缩放会移动光标；本地版不走指针路径。
/// </summary>
internal partial class BarWindow
{
    private readonly List<string> _workbenchSink = [];

    private int _workbenchSinkFired;

    private bool _workbenchSinkArmed;

    /// <summary>事件汇：WorkbenchAction 的第二只订户；真实执行者照常跑（save-as-new 落库可查）。</summary>
    internal void ProbeSinkStart()
    {
        if (_workbenchSinkArmed)
        {
            _workbenchSink.Clear();
            return;
        }

        _workbenchSinkArmed = true;
        EnsurePreview().WorkbenchAction += (action, id, text) =>
        {
            _workbenchSinkFired++;
            _workbenchSink.Add($"{action}:{id}:{AsciiShort(text)}");
        };
    }

    internal int ProbeSinkFired => _workbenchSinkFired;

    /// <summary>汇里的事件，最多带三条（已 ASCII 化）。</summary>
    internal string ProbeSinkLine => _workbenchSinkArmed
        ? "n=" + _workbenchSink.Count + string.Concat(
            _workbenchSink.Take(3).Select((line, index) => "|" + index + "=" + line))
        : "unarmed";

    private static string AsciiShort(string text)
    {
        var keep = new string(text.Where(ch => ch is >= ' ' and <= '~').Take(48).ToArray());
        return keep.Length == text.Length ? keep : keep + "+" + text.Length + "ch";
    }

    /// <summary>按谓词找卡（save-as-new 会追加条目改变列表，卡片一律在入口解析引用）。</summary>
    internal BarCard? ProbeFindCard(Func<BarCard, bool> match)
    {
        var card = _cards.FirstOrDefault(match);
        if (card is null)
        {
            ReloadData();
            card = _cards.FirstOrDefault(match);
        }

        return card;
    }

    /// <summary>真实悬停路径出预览（同 RunPreviewCommand 的 Open 臂，BarPreview.cs:31-33）。</summary>
    internal async Task<bool> ProbeShowPreviewForAsync(BarCard card)
    {
        EnsurePreview().ShowFor(card, PlacementAnchor(AnchorFor(card) ?? WindowRect()), slide: false,
            band: ZBandPolicy.FollowsHost(Topmost));
        for (var waited = 0; waited < 30
            && (_preview is not { IsVisible: true } || _preview.CardId != card.Id); waited++)
        {
            await Task.Delay(100);
        }

        await ProbeSettleAsync();
        return _preview is { IsVisible: true };
    }

    private static async Task ProbeSettleAsync()
    {
        for (var round = 0; round < 4; round++)
        {
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        }
    }

    private async Task<bool> ProbeWaitAsync(Func<bool> done, int ticks)
    {
        for (var waited = 0; waited < ticks && !done(); waited++)
        {
            await Task.Delay(100);
        }

        return done();
    }

    private async Task ClosePreviewAsync()
    {
        if (_preview is not { IsVisible: true } preview)
        {
            return;
        }

        if (preview.ProbePinned)
        {
            preview.ProbeClickPin();
            if (preview.ProbeDiscardVisible) preview.ProbeConfirmDiscard();
        }
        else
        {
            preview.TakeDown();
        }

        await ProbeWaitAsync(() => _preview is not { IsVisible: true }, 30);
        await Task.Delay(120);
    }

    /// <summary>等原图落位（ProbeImagePixelSize 的宽越过缩略图的 320）。</summary>
    private async Task<bool> ProbeWaitOriginalAsync()
    {
        for (var waited = 0; waited < 50; waited++)
        {
            var size = _preview?.ProbeImagePixelSize ?? "none";
            var head = size.Split('x')[0];
            if (int.TryParse(head, out var pixels) && pixels > 320)
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }

    private static int ProbeWidthOf(string size)
        => int.TryParse(size.Split('x')[0], out var width) ? width : 0;

    // --- preview-workbench：跨显陈旧矩阵 ----------------------------------------

    internal static async void ProbeLocalWorkbench(AppShell shell)
    {
        if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard
            || DebugOverrides.ProbeDirectory is not { } directory) return;
        var io = new PasteFixture();
        var bar = new BarWindow(shell.Store, shell.Icons, io, new SelectionCapture(io),
            shell.Settings with { BarPinned = true, PreviewOnHover = false, BarEdgeDock = false },
            shell.FileIcons, shell.FileProbe)
        { ShowActivated = false, IsHitTestVisible = false, Topmost = false };
        var log = new StringBuilder();
        try
        {
            bar.Show();
            bar.EnsurePreview().IsHitTestVisible = false;
            await ProbeSettleAsync();
            log.Append(await bar.ProbeWorkbenchMatrixAsync(localInput: true));
        }
        catch (Exception failure)
        {
            // expected: a missing step is a failure, never log the underlying item.
            log.AppendLine($"error|type={failure.GetType().Name}|at={failure.TargetSite?.Name}");
        }
        finally
        {
            bar.Close();
            log.AppendLine($"local|writes={io.Writes}|pastes={io.Pastes}|pointer={ProbePointerRequested}");
            File.WriteAllText(Path.Combine(directory, "preview-workbench-local.log"), log.AppendLine("done").ToString());
        }
    }

    /// <summary>钉 textA 改草稿 → 拔 → 预览 textB → 未钉点遗留芯片 → 钉/拔 3 轮再点 →
    /// 文字→图片→链接 → 图片平移后换图 → 钉着删卡 → Esc 与双击。逐段一行。</summary>
    internal async Task<string> ProbeWorkbenchMatrixAsync(bool localInput = false)
    {
        void ZoomIn(PreviewWindow window)
        {
            if (localInput) window.ProbeLocalWheel(window.ProbeBoxCenterOnScreen, 120);
            else window.ProbeWheel(120);
        }

        var log = new StringBuilder();
        var textA = ProbeFindCard(card => card.Text.Contains("01 - short placeholder", StringComparison.Ordinal));
        var textB = ProbeFindCard(card => card.Text.Contains("placeholder line 02", StringComparison.Ordinal));
        var link = ProbeFindCard(card => card.Text.Contains("link-03", StringComparison.Ordinal));
        var img1 = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 800);
        var img2 = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 640);
        var longText = ProbeFindCard(card => card.Text.Contains("long placeholder body text", StringComparison.Ordinal));
        if (textA is null || textB is null || link is null || img1 is null || img2 is null || longText is null)
        {
            return "w|cards=False\n";
        }

        var store0 = _store.Count();
        ProbeSinkStart();
        log.AppendLine(FormattableString.Invariant($"w|step=baseline|store0={store0}"));

        // A. 钉 textA 设草稿 → 拔 → 预览 textB：叠印与串台的现场。
        await ProbeShowPreviewForAsync(textA);
        _preview!.ProbeClickPin();
        await Task.Delay(200);
        var pinChips = _preview.ProbeChipActions;
        var safe = _preview.ProbeCanResumeDraft("DRAFT-A-0123456789");
        log.AppendLine($"w|step=draft|safe={safe}|actionsVisible={_preview.ProbeActionRowVisible}");
        await ClosePreviewAsync();
        await ProbeShowPreviewForAsync(textB);
        var shown = _preview!;
        log.AppendLine(FormattableString.Invariant(
            $"w|step=A-text-text|pinChips={pinChips}|editVisible={shown.ProbeEditHostVisible}|textBodyVisible={shown.ProbeTextHostVisible}|draftIsA={shown.ProbeDraftTextIs("DRAFT-A-0123456789")}|draftLen={shown.ProbeDraftTextLength}|chipsVisible={shown.ProbeActionRowVisible}|chips={shown.ProbeChipActions}|teachVisible={shown.ProbeTeachVisible}|metaVisible={shown.ProbeMetaVisible}"));

        // B. 未钉状态点遗留芯片：事件照发，带的是上一条的草稿。
        var firedBefore = ProbeSinkFired;
        var clicked = shown.ProbeChipClick("save-as-new");
        await Task.Delay(400);
        log.AppendLine(FormattableString.Invariant(
            $"w|step=B-chip-unpinned|clicked={clicked}|fired={ProbeSinkFired - firedBefore}|store={_store.Count() - store0}|{ProbeSinkLine}"));
        await ClosePreviewAsync();

        // C. 钉/拔 3 轮（A 里第 1 钉，共 5 钉）后一次点击：一次触发 5 个 handler。
        for (var round = 0; round < 3; round++)
        {
            await ProbeShowPreviewForAsync(textB);
            _preview!.ProbeClickPin();
            await Task.Delay(150);
            await ClosePreviewAsync();
        }

        await ProbeShowPreviewForAsync(textB);
        _preview!.ProbeClickPin();
        await Task.Delay(200);
        _preview.ProbeSetDraft("DRAFT-B-9876543210");
        firedBefore = ProbeSinkFired;
        var clickedC = _preview.ProbeChipClick("save-as-new");
        await Task.Delay(500);
        var saved = !_preview.HasEditedText && _store.Count() == store0 + 1
            && _workbenchSink.LastOrDefault() == $"save-as-new:{textB.Id}:DRAFT-B-9876543210";
        log.AppendLine(FormattableString.Invariant(
            $"w|step=C-accumulate|clicked={clickedC}|clicksFired={ProbeSinkFired - firedBefore}|store={_store.Count() - store0}|saved={saved}"));
        await ClosePreviewAsync();

        // D. 文字→图片→链接：芯片表随形态换，残留的下一显还带着上一形态。
        await ProbeShowPreviewForAsync(img1);
        _preview!.ProbeClickPin();
        await Task.Delay(300);
        var imgChips = _preview.ProbeChipActions;
        var imgEditVisible = _preview.ProbeEditHostVisible;
        for (var tick = 0; tick < 4; tick++)
        {
            ZoomIn(_preview);
            await Task.Delay(60);
        }

        var scaleAfterWheel = _preview.ProbeScale;
        await ClosePreviewAsync();
        await ProbeShowPreviewForAsync(link);
        var linkChips = _preview.ProbeChipActions;
        firedBefore = ProbeSinkFired;
        var crossClicked = _preview!.ProbeChipClick("copy-image");
        await Task.Delay(300);
        log.AppendLine(FormattableString.Invariant(
            $"w|step=D-text-image-link|imgChips={imgChips}|imgEditVisible={imgEditVisible}|scaleAfterWheel={scaleAfterWheel:F6}|linkChips={linkChips}|crossClicked={crossClicked}|fired={ProbeSinkFired - firedBefore}|{ProbeSinkLine}"));
        await ClosePreviewAsync();

        if (localInput)
        {
            foreach (var bottomRight in new[] { false, true })
            {
                if (!await ProbeShowPreviewForAsync(img1) || _preview is not { } panel) break;
                panel.ProbeClickPin();
                if (!await ProbeWaitOriginalAsync()) break;
                await ProbeSettleAsync();
                var at = panel.ProbeCornerAnchor(bottomRight);
                var initial = panel.ProbeLocalAt(at);
                var pixels = panel.ProbeDisplayedPixels();
                var contained = panel.ProbeInsideWorkArea();
                panel.ProbeLocalWheel(at, 120);
                await ExpressionFlow.Wait(() => panel.ProbeWheelIdle);
                await ProbeSettleAsync();
                var drift = ProbeDistance(initial, panel.ProbeLocalAt(at));
                var up = panel.ProbeDisplayedPixels();
                contained &= panel.ProbeInsideWorkArea();
                var scaled = Math.Abs(up.Width - 1.25 * pixels.Width) <= 2 && Math.Abs(up.Height - 1.25 * pixels.Height) <= 2;
                panel.ProbeLocalWheel(at, -120);
                await ExpressionFlow.Wait(() => panel.ProbeWheelIdle);
                await ProbeSettleAsync();
                var back = ProbeDistance(initial, panel.ProbeLocalAt(at));
                var restored = panel.ProbeDisplayedPixels();
                contained &= panel.ProbeInsideWorkArea();
                scaled &= Math.Abs(restored.Width - pixels.Width) <= 2 && Math.Abs(restored.Height - pixels.Height) <= 2;
                var corner = bottomRight ? "end" : "start";
                log.AppendLine(FormattableString.Invariant(
                    $"w|step=corner-{corner}|contained={contained}|scaled={scaled}|up={drift:F3}|back={back:F3}"));
                await ClosePreviewAsync();
            }
        }

        // E. 图片→图片：缩放/平移原样带进下一张。
        await ProbeShowPreviewForAsync(img1);
        _preview!.ProbeClickPin();
        await Task.Delay(300);
        _ = _preview.ProbeZoomCosts();
        for (var tick = 0; tick < 4; tick++) ZoomIn(_preview);
        await Task.Delay(200);
        var burstScale = _preview.ProbeScale;
        log.AppendLine(FormattableString.Invariant(
            $"w|step=burst|scale={burstScale:F6}|{_preview.ProbeZoomCosts()}"));
        // Four ticks still fit on some displays. Measure the burst first,
        // then get a genuinely pannable viewport before testing a card switch.
        for (var extra = 0; extra < 6 && _preview.ProbeOverflow <= 1.001; extra++)
        {
            ZoomIn(_preview);
            await Task.Delay(100);
        }
        var beforePan = _preview.ProbeOrigin;
        if (localInput) _preview.ProbeLocalPan(40, 20);
        else
        {
            var center = _preview.ProbeImageCenter;
            await _preview.ProbePressAtAsync(center.X, center.Y);
            await _preview.ProbeMoveToAsync(center.X + 40, center.Y + 20);
            await _preview.ProbeReleaseAsync();
        }
        var originAfterPan = _preview.ProbeOrigin;
        ZoomIn(_preview); // 尚未布局的下一拍也不能串到下一张图。
        await ClosePreviewAsync();
        await ProbeShowPreviewForAsync(img2);
        log.AppendLine(FormattableString.Invariant(
            $"w|step=E-image-image|originAfterPan={originAfterPan}|panChanged={originAfterPan != beforePan}|scale={_preview!.ProbeScale:F6}|origin={_preview.ProbeOrigin}"));
        if (localInput)
        {
            var panel = _preview;
            var original = panel.ProbeDisplayedPixels();
            async Task<bool> Burst(int delta, int count, double ratio)
            {
                var at = panel.ProbeBoxCenterOnScreen;
                for (var i = 0; i < count; ++i) panel.ProbeLocalWheel(at, delta);
                await ExpressionFlow.Wait(() => panel.ProbeWheelIdle);
                var actual = panel.ProbeDisplayedPixels();
                return Math.Abs(panel.ProbeScale - ratio) < .0001
                    && Math.Abs(actual.Width - original.Width * ratio) <= 2
                    && Math.Abs(actual.Height - original.Height * ratio) <= 2;
            }
            _ = panel.ProbeZoomCosts();
            var fine = await Burst(15, 8, 1.25);
            var costs = panel.ProbeZoomCosts();
            var back = await Burst(-120, 1, 1);
            var doubleStep = await Burst(240, 1, 1.5625);
            var restored = await Burst(-60, 4, 1);
            log.AppendLine($"w|step=precision|fine={fine}|back={back}|double={doubleStep}|restored={restored}|{costs}");

            var dpi = VisualTreeHelper.GetDpi(panel).DpiScaleX;
            var centerBefore = panel.ProbeImageCenterOnScreen;
            for (var i = 0; i < 40; i++) panel.ProbeLocalWheel(centerBefore, -120);
            await ExpressionFlow.Wait(() => panel.ProbeWheelIdle);
            var centerAfter = panel.ProbeImageCenterOnScreen;
            var floorSize = panel.ProbeDisplayedPixels();
            for (var i = 0; i < 4; i++) panel.ProbeLocalWheel(centerAfter, 120);
            await ExpressionFlow.Wait(() => panel.ProbeWheelIdle);
            var centerGrown = panel.ProbeImageCenterOnScreen;
            var grown = panel.ProbeDisplayedPixels();
            log.AppendLine(FormattableString.Invariant(
                $"w|step=minimum|floor={floorSize.Width / dpi:F3}|grow={grown.Width / dpi:F3}|shrinkDrift={(centerAfter - centerBefore).Length / dpi:F3}|growDrift={(centerGrown - centerAfter).Length / dpi:F3}"));
            log.AppendLine("w|step=dismissing|" + await panel.ProbeDismissingImage());
        }
        await ClosePreviewAsync();

        // F. 钉着删卡：强制收起跳过视觉复位——图钉、元信息行、下一击的语义全串。
        await ProbeShowPreviewForAsync(longText);
        _preview!.ProbeClickPin();
        await Task.Delay(200);
        ProbeRemoveCard(longText);
        await Task.Delay(400);
        var pinnedAfterRemove = _preview.ProbePinned;
        var glyphAfterRemove = _preview.ProbePinGlyph;
        await ProbeWaitAsync(() => _preview is not { IsVisible: true }, 30);
        await Task.Delay(150);
        await ProbeShowPreviewForAsync(textB);
        var whenVisible = _preview.ProbeWhenVisible;
        var kindVisible = _preview.ProbeKindVisible;
        var pinnedBefore = _preview.ProbePinned;
        var glyphBeforeClick = _preview.ProbePinGlyph;
        _preview.ProbeClickPin();
        await Task.Delay(200);
        log.AppendLine(FormattableString.Invariant(
            $"w|step=F-forced|pinnedAfterRemove={pinnedAfterRemove}|glyph={glyphAfterRemove}|whenVisible={whenVisible}|kindVisible={kindVisible}|pinnedBefore={pinnedBefore}|glyphBeforeClick={glyphBeforeClick}|pinnedAfterClick={_preview.ProbePinned}"));
        await ClosePreviewAsync();

        // G. Esc 退出编辑（宣称有、实际无）与双击复位（处理器从未接线）。
        await ProbeShowPreviewForAsync(textB);
        _preview!.ProbeClickPin();
        await Task.Delay(200);
        _preview.ProbeEscapeInEdit();
        await Task.Delay(250);
        var editStillVisible = _preview.ProbeEditHostVisible;
        await ClosePreviewAsync();
        await ProbeShowPreviewForAsync(img1);
        _preview!.ProbeClickPin();
        await Task.Delay(300);
        for (var tick = 0; tick < 4; tick++)
        {
            ZoomIn(_preview);
            await Task.Delay(60);
        }

        await _preview.ProbeDoubleClickAsync(localInput);
        await Task.Delay(250);
        log.AppendLine(FormattableString.Invariant(
            $"w|step=G-esc-dblclick|editStillVisible={editStillVisible}|square={_preview.ProbeSquare}|size={_preview.ProbeWindowSize}|scaleAfterDblClick={_preview.ProbeScale:F6}"));
        await ClosePreviewAsync();

        // H. 钉住后整窗可拖：拖 (60, 40)（局部 DIP），窗口跟动；同卡再显不回锚。
        await ProbeShowPreviewForAsync(img1);
        _preview!.ProbeClickPin();
        await Task.Delay(300);
        var xy0 = _preview.ProbeWindowXY;
        var step = "H-local-move";
        var drag = "";
        if (localInput) _preview.ProbeLocalMove();
        else
        {
            step = "H-window-drag";
            var hCenter = _preview.ProbeImageCenter;
            var startedDrag = await _preview.ProbePressAtAsync(hCenter.X, hCenter.Y);
            var atStart = _preview.ProbeDragState();
            var movedDrag = await _preview.ProbeMoveToAsync(hCenter.X + 60, hCenter.Y + 40);
            var atMove = _preview.ProbeDragState();
            await _preview.ProbeReleaseAsync();
            drag = $"|pressed={startedDrag}|moved={movedDrag}|start={atStart}|move={atMove}";
        }
        await Task.Delay(150);
        var xy1 = _preview.ProbeWindowXY;
        await ProbeShowPreviewForAsync(img1);   // 同卡再显：不许回锚。
        await ProbeSettleAsync();
        var xy2 = _preview.ProbeWindowXY;
        log.AppendLine(FormattableString.Invariant(
            $"w|step={step}|xy0={xy0}|xy1={xy1}|xy2={xy2}|pinned={_preview.ProbePinned}{drag}"));
        await ClosePreviewAsync();

        // I. 颜色条目：芯片表只有「复制色值」——不碰剪贴板，只验表。
        var color = ProbeFindCard(card => card.Subtype == Shiyu.Core.EntrySubtype.Color);
        if (color is not null)
        {
            await ProbeShowPreviewForAsync(color);
            _preview!.ProbeClickPin();
            await Task.Delay(300);
            log.AppendLine(FormattableString.Invariant(
                $"w|step=color-chips|chips={_preview.ProbeChipActions}"));

            // 拔钉再收：钉着的预览不认 TakeDown，带着钉住态进下一行，下一行的「钉住」点下去反而是拔钉（QA F-08）。
            await ClosePreviewAsync();
            await Task.Delay(200);
        }

        // J. 邮箱条目：芯片含「存为新条目」——点它入探针库（不碰剪贴板）。
        var email = ProbeFindCard(card => card.Subtype == Shiyu.Core.EntrySubtype.Email);
        if (email is not null)
        {
            var before = _store.Count();
            await ProbeShowPreviewForAsync(email);
            _preview!.ProbeClickPin();
            await Task.Delay(300);
            var chips = _preview.ProbeChipActions;
            _preview.ProbeChipClick("save-as-new");
            await Task.Delay(400);
            log.AppendLine(FormattableString.Invariant(
                $"w|step=email-save|chips={chips}|added={_store.Count() - before}"));
            await ClosePreviewAsync();
            await Task.Delay(200);
        }

        // K. 文件条目（芯片表「打开/定位/复制路径」——只验表，不真开）。
        var files = ProbeFindCard(card => card.Kind == EntryKind.Files);
        if (files is not null)
        {
            await ProbeShowPreviewForAsync(files);
            _preview!.ProbeClickPin();
            await Task.Delay(300);
            log.AppendLine(FormattableString.Invariant(
                $"w|step=files-chips|chips={_preview.ProbeChipActions}"));
            await ClosePreviewAsync();
            await Task.Delay(200);
        }

        return log.ToString();
    }

    /// <summary>直调私有 RemoveCard：删卡强制收起的真实路径（BarCards.cs:758-767）。</summary>
    internal void ProbeRemoveCard(BarCard card) => RemoveCard(card);

    // --- preview-multipin：Ctrl+T 与同时钉住多扇（用户需求 2026-10-28）------------------------

    /// <summary>此刻看得见的预览窗：(总数, 钉着的数)。</summary>
    private static (int Visible, int Pinned) ProbePreviewWindows()
    {
        var shown = Application.Current.Windows.OfType<PreviewWindow>().Where(window => window.IsVisible).ToList();
        return (shown.Count, shown.Count(window => window.IsPinned));
    }

    /// <summary>
    /// 选中一张卡按 Ctrl+T（直调它触发的那个方法：修饰键合成不了）→ 再选一张按 Ctrl+T → 按住 Space 看第三张（走
    /// 预览策略的真实打开路径）→ 取消钉住最早的一扇 → 连钉十扇看上限 → 删掉一张钉着的卡 → 再按 Ctrl+T 取消。
    /// </summary>
    internal async Task<string> ProbeMultiPinAsync()
    {
        var log = new StringBuilder();
        var rows = VisibleRows.Where(card => card.Kind != EntryKind.Files)
            .OrderByDescending(card => card.Kind == EntryKind.Text).Take(13).ToList();
        if (rows.Count < 13 || rows[7].Kind != EntryKind.Text)
        {
            return FormattableString.Invariant($"multipin|cards={rows.Count}\n");
        }

        async Task Settle() => await Task.Delay(350);

        Select(rows[0]);
        PinPreviewFromKey();
        await Settle();
        var (visible, pinned) = ProbePreviewWindows();
        log.AppendLine(FormattableString.Invariant(
            $"pinkey|visible={visible}|pinned={pinned}|shows={_preview?.CardId == rows[0].Id}"));

        Select(rows[1]);
        PinPreviewFromKey();
        await Settle();
        (visible, pinned) = ProbePreviewWindows();
        log.AppendLine(FormattableString.Invariant(
            $"second|visible={visible}|pinned={pinned}|aside={_pinnedPreviews.Count}|shows={_preview?.CardId == rows[1].Id}"));
        var edited = _preview!;
        edited.ProbeSetDraft("keep this draft");

        RunPreviewCommand(_previewPolicy.SpaceDown(rows[2].Id));
        await Settle();
        (visible, pinned) = ProbePreviewWindows();
        log.AppendLine(FormattableString.Invariant(
            $"hover|visible={visible}|pinned={pinned}|hoverPinned={_preview?.IsPinned}|shows={_preview?.CardId == rows[2].Id}"));
        RunPreviewCommand(_previewPolicy.SpaceUp());
        await Settle();

        var oldest = _pinnedPreviews.FirstOrDefault();
        oldest?.TogglePin();
        await Task.Delay(600);
        (visible, pinned) = ProbePreviewWindows();
        log.AppendLine(FormattableString.Invariant(
            $"unpin|visible={visible}|pinned={pinned}|aside={_pinnedPreviews.Count}|closed={oldest is not null && !Application.Current.Windows.OfType<PreviewWindow>().Contains(oldest)}"));

        var peak = 0;
        foreach (var card in rows.Skip(3).Take(10))
        {
            Select(card);
            PinPreviewFromKey();
            await Task.Delay(120);
            peak = Math.Max(peak, ProbePreviewWindows().Pinned);
        }

        await Settle();
        (visible, pinned) = ProbePreviewWindows();
        log.AppendLine(FormattableString.Invariant(
            $"cap|visible={visible}|pinned={pinned}|peak={peak}|draft={edited.IsVisible && edited.ProbeDraftTextIs("keep this draft")}|newest={_preview?.CardId == rows[12].Id}"));

        // 删掉一张钉在一旁的卡：钉着它的那扇强制收起、关掉。
        var doomedId = _pinnedPreviews.LastOrDefault()?.CardId;
        if (doomedId is { } id && VisibleRows.FirstOrDefault(card => card.Id == id) is { } doomed)
        {
            RemoveCard(doomed);
        }

        await Task.Delay(600);
        log.AppendLine(FormattableString.Invariant(
            $"delete|stillShown={Application.Current.Windows.OfType<PreviewWindow>().Any(window => window.IsVisible && window.CardId == doomedId)}"));

        // 开着的正钉着选中的卡：Ctrl+T 取消。
        Select(rows[12]);
        PinPreviewFromKey();
        await Task.Delay(600);
        log.AppendLine(FormattableString.Invariant(
            $"toggle|newestPinned={Application.Current.Windows.OfType<PreviewWindow>().Any(window => window.IsVisible && window.IsPinned && window.CardId == rows[12].Id)}"));

        ClosePinnedPreviews();
        foreach (var card in rows.Take(8))
        {
            Select(card);
            PinPreviewFromKey();
            _preview!.ProbeSetDraft($"draft {card.Id}");
        }

        // 只预览第九张时不淘汰；八个窗口均有修改时点击图钉也不能丢弃任何一个。
        RunPreviewCommand(_previewPolicy.SpaceDown(rows[8].Id));
        await Settle();
        var beforePin = ProbePreviewWindows();
        _preview!.ProbeClickPin();
        await Settle();
        var intact = rows.Take(8).All(card => _pinnedPreviews.Any(window =>
            window.CardId == card.Id && window.IsVisible && window.IsPinned && window.ProbeDraftTextIs($"draft {card.Id}")));
        log.AppendLine(FormattableString.Invariant(
            $"drafts|visibleBefore={beforePin.Visible}|pinnedBefore={beforePin.Pinned}|intact={intact}|ninthPinned={_preview.IsPinned}"));
        RunPreviewCommand(_previewPolicy.SpaceUp());
        ClosePinnedPreviews();
        _preview?.TakeDown(force: true);
        return log.ToString();
    }

    // --- preview-anchor：缩放锚点漂移 --------------------------------------------

    /// <summary>平移后再在同一屏幕点滚轮：光标下的图像点该不动（漂移 = 前后读数差）。</summary>
    internal async Task<string> ProbeAnchorAsync()
    {
        var log = new StringBuilder();
        var img1 = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 800);
        if (img1 is null)
        {
            return "anchor|card=False\n";
        }

        await ProbeShowPreviewForAsync(img1);
        if (_preview is not { IsVisible: true } preview)
        {
            return "anchor|notVisible\n";
        }

        preview.ProbeClickPin();
        await Task.Delay(300);
        if (!await ProbeWaitOriginalAsync())
        {
            log.AppendLine("anchor|original=False");
            return log.ToString();
        }

        var center = preview.ProbeImageCenter;
        for (var tick = 0; tick < 4; tick++)
        {
            if (!await preview.ProbeWheelAtAsync(center.X, center.Y, 120))
            {
                log.AppendLine($"anchor|cursor=False|error={preview.ProbeCursorError}");
                return log.ToString();
            }

            await Task.Delay(80);
        }

        var scale1 = preview.ProbeScale;
        var originBeforePan = preview.ProbeOrigin;
        var overflow = preview.ProbeOverflow;
        await preview.ProbePressAtAsync(center.X, center.Y);
        var start = preview.ProbeDragState();
        await preview.ProbeMoveToAsync(center.X + 40, center.Y + 20);
        var end = preview.ProbeDragState();
        await preview.ProbeReleaseAsync();
        var originAfterPan = preview.ProbeOrigin;

        // 第二段缩放钉在同一个屏幕点——框的可见中心（放大后内容中心早已在框外，绕框外的点放大会撞上平移的边界）：
        // 漂移只许来自处理器自己的锚点算术。起点读数在平移之后、就在这一点上读。
        var fixedScreen = preview.ProbeBoxCenterOnScreen;
        if (!preview.ProbeCursorToScreen(fixedScreen.X, fixedScreen.Y))
        {
            log.AppendLine($"anchor|cursor=False|error={preview.ProbeCursorError}");
            return log.ToString();
        }
        await PreviewWindow.ProbePumpAsync();
        var u1 = preview.ProbeLocalUnderCursor;
        for (var tick = 0; tick < 4; tick++)
        {
            if (!preview.ProbeCursorToScreen(fixedScreen.X, fixedScreen.Y))
            {
                log.AppendLine($"anchor|cursor=False|error={preview.ProbeCursorError}");
                return log.ToString();
            }

            await PreviewWindow.ProbePumpAsync();
            preview.ProbeWheel(120);
            await Task.Delay(80);
        }

        var scale2 = preview.ProbeScale;
        var u2 = preview.ProbeLocalUnderCursor;
        var drift = ProbeDistance(u1, u2);
        // 同一落点连续缩回适应档：从框内平移过渡到收紧外框，落点不能随收框跳走。
        for (var tick = 0; tick < 8; tick++) preview.ProbeWheel(-120);
        await Task.Delay(250);
        var shrinkDrift = ProbeDistance(u2, preview.ProbeLocalUnderCursor);
        log.AppendLine(FormattableString.Invariant(
            $"anchor|scale1={scale1:F6}|u1={u1}|originBeforePan={originBeforePan}|originAfterPan={originAfterPan}|overflow={overflow:F4}|start={start}|end={end}|scale2={scale2:F6}|u2={u2}|drift={drift:F3}|shrinkDrift={shrinkDrift:F3}|fit={preview.ProbeScale:F6}|settled={preview.ProbeOverflow:F6}"));
        await ClosePreviewAsync();
        return log.ToString();
    }

    private static double ProbeDistance(string a, string b)
    {
        var first = a.Split(';');
        var second = b.Split(';');
        if (first.Length != 2 || second.Length != 2
            || !double.TryParse(first[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var ax)
            || !double.TryParse(first[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ay)
            || !double.TryParse(second[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var bx)
            || !double.TryParse(second[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var by))
        {
            return -1;
        }

        return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }

    // --- preview-zoom-perf：滚轮/平移的响应度 ------------------------------------

    internal async Task<string> ProbeZoomPerfAsync(bool localInput, App.ZoomCopyLoad? copies)
    {
        var log = new StringBuilder();
        var large = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 3840);
        var small = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 900);
        if (large is null || small is null)
        {
            return "zoom|cards=False\n";
        }

        // Rendering 的订阅本身会让 WPF 不停渲染静止窗口。相同负载独立跑两次，
        // 第一遍测输入、第二遍测帧隙；第二遍的输入延迟也保留在原始日志供交叉排查。
        foreach (var frames in new[] { false, true })
        {
            var suffix = frames ? "Frames" : "";
            await ProbeZoomRoundsAsync(large, "large" + suffix, log, withPan: true, frames, localInput, copies);
            await ProbeZoomRoundsAsync(small, "small" + suffix, log, withPan: false, frames, localInput, copies);
        }
        if (localInput) await ProbeLocalAnchorAsync(log);
        return log.ToString();
    }

    private async Task ProbeLocalAnchorAsync(StringBuilder log)
    {
        var image = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 800);
        if (image is null || !await ProbeShowPreviewForAsync(image) || _preview is not { } preview) return;
        preview.ProbeClickPin();
        await Task.Delay(300);
        if (!await ProbeWaitOriginalAsync()) return;
        // The transition can occur before or after 1.25^4 depending on
        // the work area. A missing transition must not read as zero drift.
        var ticks = 0;
        var crossing = double.NaN;
        var peak = 0d;
        void Observe(double distance, int step)
        {
            if (distance < 0 || Math.Abs(preview.ProbeScale - Math.Pow(1.25, step)) > .001)
                peak = double.NaN;
            else peak = Math.Max(peak, distance);
        }
        while (ticks < 4 || (preview.ProbeOverflow <= 1.001 && ticks < 8))
        {
            var fitted = preview.ProbeOverflow <= 1.001;
            var center = preview.ProbeBoxCenterOnScreen;
            var start = preview.ProbeLocalAt(center);
            var xy = preview.ProbeWindowXY;
            preview.ProbeLocalWheel(center, 120);
            await Task.Delay(ticks < 4 ? 80 : 100);
            await ProbeSettleAsync();
            ticks++;
            var end = preview.ProbeLocalAt(center);
            Observe(ProbeDistance(start, end), ticks);
            if (!fitted || preview.ProbeOverflow <= 1.001) continue;
            crossing = ProbeDistance(start, end);
            log.AppendLine(FormattableString.Invariant(
                $"cross|tick={ticks}|start={start}|end={end}|from={xy}|to={preview.ProbeWindowXY}|overflow={preview.ProbeOverflow:F4}|drift={crossing:F3}"));
        }
        var origin = preview.ProbeOrigin;
        preview.ProbeLocalPan(40, 20);
        var moved = origin != preview.ProbeOrigin && Math.Abs(preview.ProbeScale - Math.Pow(1.25, ticks)) < 0.001;
        var at = preview.ProbeBoxCenterOnScreen;
        var before = preview.ProbeLocalAt(at);
        var total = Math.Min(9, ticks + 4);
        for (var i = ticks; i < total; i++)
        {
            preview.ProbeLocalWheel(at, 120);
            await Task.Delay(80);
            await ProbeSettleAsync();
            Observe(ProbeDistance(before, preview.ProbeLocalAt(at)), i + 1);
        }
        var after = preview.ProbeLocalAt(at);
        moved &= Math.Abs(preview.ProbeScale - Math.Pow(1.25, total)) < 0.001;
        for (var i = 0; i < total; i++) preview.ProbeLocalWheel(at, -120);
        await Task.Delay(250);
        var settled = Math.Abs(preview.ProbeScale - 1) < 0.001 && preview.ProbeOverflow == 1;
        log.AppendLine(FormattableString.Invariant(
            $"anchor|img=local|moved={moved}|settled={settled}|crossing={crossing:F3}|drift={ProbeDistance(before, after):F3}|shrinkDrift={ProbeDistance(after, preview.ProbeLocalAt(at)):F3}|steps={total}|peak={peak:F3}"));
        await ClosePreviewAsync();
    }

    /// <summary>放大 120 拍（+ 平移 30 拍 + 收尾 40 拍）逐段量：Input 针（UI 线程）与
    /// CompositionTarget.Rendering 回调间隙（WPF 帧节奏，不代表显示器实际呈现时刻）。</summary>
    private async Task ProbeZoomRoundsAsync(BarCard card, string label, StringBuilder log, bool withPan,
        bool frames, bool localInput, App.ZoomCopyLoad? copies)
    {
        await ProbeShowPreviewForAsync(card);
        if (_preview is not { IsVisible: true } preview)
        {
            log.AppendLine(FormattableString.Invariant($"zoom|img={label}|visible=False"));
            return;
        }

        preview.ProbeClickPin();
        await Task.Delay(300);
        await ProbeWaitOriginalAsync();
        var wheelAt = preview.ProbeBoxCenterOnScreen;
        if (!localInput && !preview.ProbeCursorToScreen(wheelAt.X, wheelAt.Y))
        {
            log.AppendLine($"zoom|img={label}|cursor=False|error={preview.ProbeCursorError}");
            await ClosePreviewAsync();
            return;
        }
        await PreviewWindow.ProbePumpAsync();
        _ = preview.ProbeZoomCosts(); // 清掉上一张图收尾缩小和双击的样本。

        var clock = Stopwatch.StartNew();
        var tracing = localInput && DebugOverrides.ProbeText is "wheel-trace" or "mixed-trace";
        bool SamePreview() => _preview == preview && preview.ProbePinned && preview.IsVisible && preview.CardId == card.Id;
        var retained = true;
        var traces = new List<WheelTimeline>(2);
        var started = new Dictionary<DispatcherOperation, long>();
        long longest = 0;
        long busy = 0;
        void OnStarted(object? sender, DispatcherHookEventArgs e) => started[e.Operation] = clock.ElapsedTicks;
        void OnEnded(object? sender, DispatcherHookEventArgs e)
        {
            if (started.Remove(e.Operation, out var at))
            {
                var end = clock.ElapsedTicks;
                var took = end - at;
                longest = Math.Max(longest, took);
                // Re-entrant dispatcher work is part of its outer operation.
                if (started.Count != 0) return;
                preview.ProbeTimeline?.Operation(at, end, e.Operation.Priority);
                busy += took;
            }
        }

        var latencies = new List<double>();
        using var stop = new System.Threading.CancellationTokenSource();
        var pinger = System.Threading.Tasks.Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var posted = clock.ElapsedTicks;
                await Dispatcher.InvokeAsync(
                    () => latencies.Add((clock.ElapsedTicks - posted) * 1000.0 / Stopwatch.Frequency),
                    DispatcherPriority.Input);
                await Task.Delay(25);
            }
        });

        var gaps = new List<double>();
        var lastFrame = clock.Elapsed;
        void OnRendering(object? sender, EventArgs e)
        {
            var now = clock.Elapsed;
            preview.ProbeTimeline?.Frame();
            gaps.Add((now - lastFrame).TotalMilliseconds);
            lastFrame = now;
        }

        static double At(List<double> values, double share)
        {
            if (values.Count == 0)
            {
                return -1;
            }

            values.Sort();
            return values[Math.Min(values.Count - 1, (int)Math.Floor(values.Count * share))];
        }

        void Emit(string name, Stopwatch watch, int latFrom, int gapFrom, long busyFrom)
        {
            preview.ProbeTimeline?.Stop();
            preview.ProbeTimeline = null;
            var input = latencies.Skip(latFrom).ToList();
            var frame = gaps.Skip(gapFrom).ToList();
            var longestMs = longest * 1000.0 / Stopwatch.Frequency;
            var busyPct = 100.0 * (busy - busyFrom) / Math.Max(1, watch.ElapsedTicks);
            log.AppendLine(FormattableString.Invariant(
                $"{name}|img={label}|ms={watch.Elapsed.TotalMilliseconds:F0}|pings={input.Count}|inputMaxMs={At(input, 1):F3}|inputP95Ms={At(input, 0.95):F3}|longestOpMs={longestMs:F3}|busyPct={busyPct:F0}|frames={frame.Count}|gapMaxMs={At(frame, 1):F3}|gapP95Ms={At(frame, 0.95):F3}"));
            longest = 0;
        }

        // UI 线程上的 await Delay 会把后续轮次按 Normal 插到 Input 前面，
        // 即便只发空轮次也测到了 74ms P95。改从后台按原 16ms 间隔独立投递到输入队列。
        // 不等 UI 消化上一拍才发下一拍；保留原有采样，另量所有滚轮从入队到处理的时间。
        async Task<List<double>> DispatchBurst(int count, int delta)
        {
            var waits = new List<double>();
            var limitReached = 0;
            await Task.Run(async () =>
            {
                var dispatched = new Task[count + (copies is null ? 0 : 3)];
                var copyIndex = 0;
                for (var tick = 0; tick < count; tick++)
                {
                    var number = tick + 1;
                    var posted = clock.ElapsedTicks;
                    dispatched[tick] = Dispatcher.InvokeAsync(() =>
                    {
                        var start = clock.ElapsedTicks;
                        waits.Add((start - posted) * 1000.0 / Stopwatch.Frequency);
                        if (delta == 0) return;
                        if (delta > 0 && limitReached == 0 && preview.ProbeScale >= PreviewImageZoom.MaxOverFit)
                            limitReached = waits.Count;
                        if (localInput) preview.ProbeLocalWheel(wheelAt, delta);
                        else preview.ProbeWheel(delta);
                        preview.ProbeTimeline?.Handler(number, posted, start);
                        if (copies is not null) retained &= SamePreview();
                    }, DispatcherPriority.Input).Task;
                    // Queue behind the designated wheel tick, not inside its
                    // handler. Neither producer waits for the UI between ticks.
                    if (copies is not null && copyIndex < 3 && number == 2 + copyIndex * (count / 3))
                    {
                        dispatched[count + copyIndex++] = Dispatcher.InvokeAsync(
                            () => copies.Copy(waits.Count), DispatcherPriority.Input).Task;
                    }
                    await Task.Delay(16);
                }
                await Task.WhenAll(dispatched);
            });
            // Keep arrival order here. At() sorts in place. Distinguish
            // delays at window growth from late stalls at the zoom limit.
            var slow = waits.Select((ms, i) => (ms, i)).Where(t => t.ms > 50).Select(t => t.i + 1);
            log.AppendLine($"late|img={label}|delta={delta}|atLimitFrom={limitReached}|ticks={string.Join(',', slow)}");
            return waits;
        }

        async Task WheelBurst(int count, int delta)
        {
            if (tracing)
            {
                var trace = new WheelTimeline(clock, delta);
                traces.Add(trace);
                preview.ProbeTimeline = trace;
            }
            var waits = await DispatchBurst(count, delta);
            log.AppendLine(FormattableString.Invariant(
                $"wheel|img={label}|delta={delta}|count={waits.Count}|maxMs={At(waits, 1):F3}|p95Ms={At(waits, 0.95):F3}"));
        }

        if (frames) CompositionTarget.Rendering += OnRendering;
        Dispatcher.Hooks.OperationStarted += OnStarted;
        Dispatcher.Hooks.OperationCompleted += OnEnded;
        Dispatcher.Hooks.OperationAborted += OnEnded;
        try
        {
            // 适应时图源的像素数：放大一开始就会换全尺寸原图，得在放大前记下。
            var fitPixels = preview.ProbeSourcePixels;
            var fitWindow = preview.ProbeWindowSize;

            // 放大段。
            var busyFrom = busy;
            var latFrom = latencies.Count;
            var gapFrom = gaps.Count;
            var watch = Stopwatch.StartNew();
            await WheelBurst(120, 120);

            await Task.Delay(150);
            var scaleAfterUp = preview.ProbeScale;
            var upWindow = preview.ProbeWindowSize;
            var upOverflow = preview.ProbeOverflow;
            Emit("zoom", watch, latFrom, gapFrom, busyFrom);
            copies?.Verify(log, label, 120, retained && SamePreview(), _cards);
            log.AppendLine("zoomcost|img=" + label + "|" + preview.ProbeZoomCosts());

            // 放大后换上原图全部像素（用户反馈 2026-10-22：放大越看越糊）：等后台解码落位。
            var sourcePixels = $"{card.PixelWidth}x{card.PixelHeight}";
            for (var waited = 0; waited < 60 && preview.ProbeSourcePixels != sourcePixels; waited++)
            {
                await Task.Delay(50);
            }

            log.AppendLine(FormattableString.Invariant(
                $"sharp|img={label}|fitPx={fitPixels}|zoomPx={preview.ProbeSourcePixels}|cardPx={card.PixelWidth}x{card.PixelHeight}"));

            if (localInput && DebugOverrides.ProbeText == "queue-control")
            {
                // Compare identical input-priority work at the same settled zoom.
                // Alternate AB/BA by image to avoid always warming the same path.
                await Task.Delay(250);
                var initial = (preview.ProbeWindowSize, preview.ProbeWindowXY, preview.ProbeDisplayedPixels(), preview.ProbeOrigin);
                var stable = preview.ProbeSourcePixels == sourcePixels && preview.ProbeScale == PreviewImageZoom.MaxOverFit;
                var idle = new List<double>();
                var limit = new List<double>();
                foreach (var delta in withPan ? new[] { 0, 120 } : new[] { 120, 0 })
                {
                    var waits = await DispatchBurst(120, delta);
                    if (delta == 0) idle = waits;
                    else limit = waits;
                    stable &= initial == (preview.ProbeWindowSize, preview.ProbeWindowXY, preview.ProbeDisplayedPixels(), preview.ProbeOrigin)
                        && preview.ProbePinned && preview.ProbeScale == PreviewImageZoom.MaxOverFit && preview.ProbeSourcePixels == sourcePixels;
                }
                stable &= preview.ProbeZoomCosts() == "n=0";
                log.AppendLine(FormattableString.Invariant(
                    $"control|img={label}|stable={stable}|idleCount={idle.Count}|idleP95={At(idle, .95):F3}|idleMax={At(idle, 1):F3}|limitCount={limit.Count}|limitP95={At(limit, .95):F3}|limitMax={At(limit, 1):F3}"));
                longest = 0;
            }

            if (withPan)
            {
                // 平移段。
                busyFrom = busy;
                latFrom = latencies.Count;
                gapFrom = gaps.Count;
                watch.Restart();
                var center = preview.ProbeViewportPoint(0, 0);
                var origin = preview.ProbeOrigin;
                var moved = localInput || await preview.ProbePressAtAsync(center.X, center.Y);
                for (var step = 1; step <= 30; step++)
                {
                    if (localInput)
                    {
                        var dpi = VisualTreeHelper.GetDpi(preview);
                        preview.ProbeLocalPan(2 / dpi.DpiScaleX, 1 / dpi.DpiScaleY);
                    }
                    else
                    {
                        var point = preview.ProbeViewportPoint(step * 2, step);
                        moved &= await preview.ProbeMoveToAsync(point.X, point.Y);
                    }
                    await Task.Delay(16);
                }

                if (!localInput) await preview.ProbeReleaseAsync();
                await Task.Delay(150);
                Emit("pan", watch, latFrom, gapFrom, busyFrom);
                log.AppendLine($"panMoved|img={label}|ok={moved && origin != preview.ProbeOrigin}|start={origin}|end={preview.ProbeOrigin}");
            }

            // 收尾段：一路缩到底（顺带核钳制与回零：缩过适应档之后窗口跟着缩，框内不再有平移）。
            busyFrom = busy;
            latFrom = latencies.Count;
            gapFrom = gaps.Count;
            watch.Restart();
            await WheelBurst(40, -120);

            await Task.Delay(150);
            Emit("wind", watch, latFrom, gapFrom, busyFrom);
            copies?.Verify(log, label, -120, retained && SamePreview(), _cards);
            var downPixels = preview.ProbeDisplayedPixels();
            log.AppendLine(FormattableString.Invariant(
                $"windcost|img={label}|displayLong={Math.Max(downPixels.Width, downPixels.Height):F1}|expectedLong={64 * VisualTreeHelper.GetDpi(preview).DpiScaleX:F1}|overflow={preview.ProbeOverflow:F5}|{preview.ProbeZoomCosts()}"));
            log.AppendLine(FormattableString.Invariant(
                $"clamps|img={label}|scaleAfterUp={scaleAfterUp:F6}|scaleAfterDown={preview.ProbeScale:F6}|origin={preview.ProbeOrigin}"));

            // 弹窗跟着图片走（用户需求 2026-10-28）：放大时窗口长到上限、框内接着放大；缩到底窗口也跟着缩。
            log.AppendLine(FormattableString.Invariant(
                $"window|img={label}|fit={fitWindow}|up={upWindow}|upOverflow={upOverflow:F3}|down={preview.ProbeWindowSize}"));

            // 双击 → 小方块，再双击 → 原图一比一（用户需求 2026-10-28）。
            await Task.Delay(600);
            var expectedActual = preview.ProbeActualSizeScale;
            await preview.ProbeDoubleClickAsync(localInput);
            await Task.Delay(250);
            var square = preview.ProbeSquare;
            var squareWindow = preview.ProbeWindowSize;
            await Task.Delay(600);
            await preview.ProbeDoubleClickAsync(localInput);
            await Task.Delay(250);
            var rendered = preview.ProbeDisplayedPixels();
            log.AppendLine(FormattableString.Invariant(
                $"actual|img={label}|square={square}|squareWindow={squareWindow}|expected={expectedActual:F4}|scale={preview.ProbeScale:F4}|stillSquare={preview.ProbeSquare}|window={preview.ProbeWindowSize}|pixelsX={rendered.Width:F2}|pixelsY={rendered.Height:F2}"));

        }
        finally
        {
            preview.ProbeTimeline = null;
            if (frames) CompositionTarget.Rendering -= OnRendering;
            Dispatcher.Hooks.OperationStarted -= OnStarted;
            Dispatcher.Hooks.OperationCompleted -= OnEnded;
            Dispatcher.Hooks.OperationAborted -= OnEnded;
            stop.Cancel();
            await pinger;
            await ClosePreviewAsync();
        }
        foreach (var trace in traces) trace.WriteTo(log, label);
    }

    // --- preview-decode-cost：4K 原图首显的冷/暖解码 -----------------------------

    internal async Task<string> ProbeDecodeCostAsync()
    {
        var log = new StringBuilder();
        var large = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 3840);
        if (large is null)
        {
            return "decode|card=False\n";
        }

        var clock = Stopwatch.StartNew();
        var latencies = new List<double>();
        using var stop = new System.Threading.CancellationTokenSource();
        var pinger = System.Threading.Tasks.Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var posted = clock.ElapsedTicks;
                await Dispatcher.InvokeAsync(
                    () => latencies.Add((clock.ElapsedTicks - posted) * 1000.0 / Stopwatch.Frequency),
                    DispatcherPriority.Input);
                await Task.Delay(25);
            }
        });

        var coldWatch = Stopwatch.StartNew();
        await ProbeShowPreviewForAsync(large);
        var landed = await ProbeWaitOriginalAsync();
        var coldMs = coldWatch.Elapsed.TotalMilliseconds;
        var px = _preview?.ProbeImagePixelSize ?? "none";
        await ClosePreviewAsync();

        var warmWatch = Stopwatch.StartNew();
        await ProbeShowPreviewForAsync(large);
        var warmLanded = ProbeWidthOf(_preview?.ProbeImagePixelSize ?? "none") > 320;
        var warmMs = warmWatch.Elapsed.TotalMilliseconds;
        stop.Cancel();
        await pinger;
        latencies.Sort();
        var inputMax = latencies.Count == 0 ? -1 : latencies[^1];
        await ClosePreviewAsync();
        log.AppendLine(FormattableString.Invariant(
            $"decode|landed={landed}|coldMs={coldMs:F0}|warmLanded={warmLanded}|warmMs={warmMs:F0}|inputMaxMs={inputMax:F0}|px={px}"));
        return log.ToString();
    }

    // --- preview-churn：显/收搅拌应力 --------------------------------------------

    internal async Task<string> ProbeChurnAsync()
    {
        var log = new StringBuilder();
        var text = ProbeFindCard(card => card.Text.Contains("placeholder line 02", StringComparison.Ordinal));
        var image = ProbeFindCard(card => card.Kind == EntryKind.Image && card.PixelWidth == 800);
        var files = ProbeFindCard(card => card.Kind == EntryKind.Files);
        if (text is null || image is null || files is null)
        {
            // 种子不对就没有测到任何东西：照实写 cards=False，并让脚本能从 error| 行看出原因。
            return ChurnCardsLines(text is not null, image is not null, files is not null);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        // Process caches its counters: without Refresh() the "after" reads would just repeat the
        // "before" snapshot and both deltas would always be 0 (audit appp02-F004).
        process.Refresh();
        var wsBefore = process.WorkingSet64;
        var handlesBefore = process.HandleCount;
        var gcBefore = GC.GetTotalMemory(false);

        var cycles = 0;
        var failedCycle = -1;
        for (var cycle = 0; cycle < 30; cycle++)
        {
            var card = (cycle % 3) switch { 0 => text, 1 => image, _ => files };
            if (!await ProbeShowPreviewForAsync(card))
            {
                failedCycle = cycle;
                break;
            }

            cycles++;
            await ProbeSettleAsync();
            await ClosePreviewAsync();
            await Task.Delay(60);
        }

        await ProbeSettleAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        process.Refresh();
        var wsAfter = process.WorkingSet64;
        var handlesAfter = process.HandleCount;
        var gcAfter = GC.GetTotalMemory(false);
        log.AppendLine(ChurnSummaryLine(cycles, cards: true, visible: failedCycle < 0, failedCycle,
            wsBefore, wsAfter, handlesBefore, handlesAfter, gcBefore, gcAfter,
            _preview?.ProbeOriginalsCount ?? -1));
        if (failedCycle >= 0)
        {
            // 「done 且无 error|」在脚本里等于流程完成；可见性失败必须留下 error| 行，
            // 否则会像以前一样仍报 flow:churn-completes PASS（审计 probes01-F004）。
            log.AppendLine(FormattableString.Invariant($"error|churn-visible|cycle={failedCycle}"));
        }

        return log.ToString();
    }

    /// <summary>preview-churn 的汇总行：cycles 是实际完整跑过的轮数，不是写死的 30。</summary>
    internal static string ChurnSummaryLine(int cycles, bool cards, bool visible, int failedCycle,
        long wsBefore, long wsAfter, long handlesBefore, long handlesAfter,
        long gcBefore, long gcAfter, int originals)
        => FormattableString.Invariant(
            $"churn|cycles={cycles}|cards={cards}|visible={visible}|failedCycle={failedCycle}|wsBeforeMB={wsBefore / 1048576.0:F0}|wsAfterMB={wsAfter / 1048576.0:F0}|wsDeltaMB={(wsAfter - wsBefore) / 1048576.0:F0}|gcBeforeMB={gcBefore / 1048576.0:F0}|gcAfterMB={gcAfter / 1048576.0:F0}|handlesBefore={handlesBefore}|handlesDelta={handlesAfter - handlesBefore}|originals={originals}");

    /// <summary>preview-churn 种子漂移（三张卡没找齐）时的日志：cards=False 加 error| 原因行。</summary>
    internal static string ChurnCardsLines(bool hasText, bool hasImage, bool hasFiles)
        => "churn|cycles=0|cards=False|visible=False|failedCycle=-1" + Environment.NewLine
            + FormattableString.Invariant(
                $"error|churn-cards|text={hasText}|image={hasImage}|files={hasFiles}") + Environment.NewLine;
}
#endif
