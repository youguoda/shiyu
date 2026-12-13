#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

// No real clipboard, global key or third-party target participates in these tests.
internal sealed class PasteFixture : IHistoryClipboard, IReversePasteClipboard, ICapturePlatform, IPasteTarget
{
    private uint _version = 10;
    private bool _owned;
    public PasteDestination State { get; set; } = PasteDestination.Ready;
    public PasteDestination PrepareForPaste() => State;
    public bool CanReceivePaste => State == PasteDestination.Ready;
    public bool LoseFocusOnWrite { get; set; }
    public bool Refuse { get; set; }
    public string Value { get; private set; } = "before";
    public int Writes { get; private set; }
    public int Pastes { get; private set; }
    public uint SequenceNumber() => _version;
    public uint ClipboardSequenceNumber() => _version;
    public bool OwnsClipboard() => _owned;
    public void OtherCopy()
    {
        _version++;
        _owned = false;
        Value = "newer";
    }

    public bool SetText(string text, uint? expectedSequence = null)
    {
        if (Refuse || (expectedSequence.HasValue && expectedSequence != _version)) return false;
        if (LoseFocusOnWrite) State = PasteDestination.Changed;
        Value = text;
        _owned = true;
        _version++;
        Writes++;
        return true;
    }

    public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null)
        => SetText($"rich:{text}:{html}:{rtf}", expectedSequence);
    public bool SetImage(byte[] png, uint? expectedSequence = null) => SetText($"image:{png.Length}", expectedSequence);
    public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null)
        => SetText($"files:{paths.Count}", expectedSequence);
    public bool Write(string text, uint? expectedSequence = null) => SetText(text, expectedSequence);
    public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new NotSupportedException();
    public ClipboardBackup? Backup() => null;
    public string? ReadClipboardText() => Value;
    public bool Restore(ClipboardBackup backup, uint? expectedSequence = null) => throw new NotSupportedException();
    public void SendCopyKeystroke() => throw new NotSupportedException();
    public void SendPasteKeystroke() => Pastes++;
    public bool ModifiersHeld() => false;
    public void Wait(TimeSpan duration) => throw new NotSupportedException();
}

public partial class App
{
    private static async void ProbePasteDelivery(AppShell shell)
    {
        if (!shell.IsProbe || !DebugOverrides.FakeBackend || DebugOverrides.ProbeClipboard) return;
        var log = new StringBuilder();
        void Check(string key, bool ok) => log.AppendLine($"{key}={ok}");
        try
        {
            var store = shell.Store;
            var now = DateTimeOffset.UtcNow;
            var rich = store.Append("formatted", "fixture", now, "<b>formatted</b>", "rtf");
            var image = store.Recent(50).First(entry => entry.Kind == EntryKind.Image);
            var original = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 140, Height = 80 };
            original.Show();
            var target = new ForegroundWindow(new WindowInteropHelper(original).Handle);
            var own = target.PrepareForPaste() == PasteDestination.Unavailable;
            original.Close();
            Check("invalid", own && target.PrepareForPaste() == PasteDestination.Unavailable
                && default(ForegroundWindow).PrepareForPaste() == PasteDestination.Unavailable);

            await BarWindow.ProbeDelivery(shell, rich, image, Check);
            await LibraryWindow.ProbeDelivery(shell, rich, image, Check);
            await ReverseInputWindow.ProbeDelivery(shell, Check);
            await PanelWindow.ProbeDelivery(shell, Check);
            await PanelWindow.ProbeIncompleteDelivery(shell, Check);
            await ReverseInputWindow.ProbeIncompleteDelivery(shell, Check);
        }
        catch (Exception failure)
        {
            // expected: failed steps must not expose clipboard or window contents.
            log.AppendLine($"error={failure.GetType().Name}:{failure.TargetSite?.Name}");
        }
        finally
        {
            File.WriteAllText(Path.Combine(DebugOverrides.ProbeDirectory!, "paste-delivery.log"), log.ToString());
        }
    }
}

// The transport contract is tested in Core. Here exercise the same interrupted
// and complete results through real WPF actions, with only memory ports.
internal sealed class LiteralDelivery : ITranslationBackend
{
    internal const string First = "Friday";
    internal const string Note = "\nNote: Do not deploy.";
    private int _calls;
    public bool MayAddPromptWrapping => false;
    public async IAsyncEnumerable<string> TranslateAsync(TranslationRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation)
    {
        var fail = Interlocked.Increment(ref _calls) == 1;
        yield return First;
        await Task.Yield();
        cancellation.ThrowIfCancellationRequested();
        if (fail) throw new TranslationFailedException(FreeEngineMessages.TencentIncomplete);
        yield return Note;
    }
}

public partial class PanelWindow
{
    internal static async Task ProbeIncompleteDelivery(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var kept = new List<string>();
        var logged = new List<string>();
        var backend = new LiteralDelivery();
        var panel = new PanelWindow(shell.Hotkeys!, io, () => backend,
            shell.Settings with { AutoCopyTranslation = true, TranslationBackend = TranslationBackendKind.Free },
            saveTranslation: (_, text) => { kept.Add(text); return TranslationSave.Saved; },
            keepTranslation: (_, text) => { kept.Add(text); return TranslationSave.Saved; },
            logTranslation: (_, text, _) => logged.Add(text))
            { ShowActivated = false, Expressions = shell.Expressions };
        try
        {
            var run = panel.TranslateAsync("周五\n注：不要部署。");
            panel._foregroundTick!.Stop();
            await run;
            await panel.Settled();
            check("partialPanel", panel._session?.State == TranslationState.Failed
                && panel.ErrorBar.IsVisible && panel.ErrorBar.Message.Contains("不完整")
                && panel.TranslatedText.Shown == LiteralDelivery.First && panel.CopyButton.IsEnabled
                && !panel.SaveButton.IsEnabled && !panel.KeepExpression.IsVisible && panel.RetryButton.IsVisible
                && io.Writes == 0 && logged.Count == 0 && kept.Count == 0);
            panel.CopyButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            check("partialManual", io.Writes == 1 && io.Value == LiteralDelivery.First && logged.Count == 0 && kept.Count == 0);
            panel.RetryButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await panel.Settled();
            const string expected = LiteralDelivery.First + LiteralDelivery.Note;
            check("completePanel", panel._session?.State == TranslationState.Finished && !panel.ErrorBar.IsVisible
                && io.Writes == 2 && io.Value == expected && logged.SequenceEqual([expected])
                && kept.SequenceEqual([expected]) && panel.KeepExpression.IsVisible);
        }
        finally { panel.CloseForGood(); }
    }

    internal static async Task ProbeDelivery(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var kept = 0;
        var panel = new PanelWindow(shell.Hotkeys!, io, () => new WholeTextBackend((_, _) => answer.Task),
            shell.Settings with { AutoCopyTranslation = true },
            keepTranslation: (_, _) => ++kept == 2 ? TranslationSave.Saved : TranslationSave.Excluded,
            saveTranslation: (_, _) => TranslationSave.AlreadyPresent)
        {
            _template = PromptTemplates.Standard,
        };
        try
        {
            var first = panel.TranslateAsync("first source");
            panel._foregroundTick!.Stop();
            io.OtherCopy();
            answer.SetResult("译文一");
            await first;
            check("panelNewer", io.Writes == 0 && io.Value == "newer" && panel.CopyLabel.Text == "未覆盖"
                && kept == 1 && panel.SaveLabel.Text == "已排除" && panel.SaveButton.IsEnabled);
            panel.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            check("duplicate", panel.SaveLabel.Text == "已存在" && !panel.SaveButton.IsEnabled);
            answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = panel.TranslateAsync("second source");
            panel._foregroundTick!.Stop();
            answer.SetResult("译文二");
            await second;
            check("panelCopy", io.Writes == 1 && io.Value == "译文二" && panel.CopyLabel.Text == "已复制"
                && kept == 2 && panel.SaveLabel.Text == "已存入");
        }
        finally
        {
            answer.TrySetResult("");
            panel.CloseForGood();
        }
    }
}

internal partial class BarWindow
{
    internal static async Task ProbeDelivery(AppShell shell, Entry rich, Entry image, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var store = shell.Store;
        var bar = new BarWindow(store, shell.Icons, io, new SelectionCapture(io),
            shell.Settings with { BarPinned = true, BarEdgeDock = false, PreviewOnHover = false },
            shell.FileIcons, shell.FileProbe);
        var signals = 0;
        var notice = "";
        bar.Pasted += () => signals++;
        bar.DeadDragNotice += message => notice = message;
        BarCard Card(long id) => bar.VisibleRows.Single(card => card.Id == id);
        try
        {
            bar.SummonAt(default, BarPlacement.Pointer(new ScreenPoint(120, 120)));
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            bar.PasteEntryTo(Card(rich.Id), io, false);
            check("rich", io.Value == "rich:formatted:<b>formatted</b>:rtf" && io.Pastes == 1 && signals == 1);
            bar.PasteEntryTo(Card(rich.Id), io, true);
            check("plain", io.Value == rich.Text && io.Pastes == 2 && signals == 2);
            io.LoseFocusOnWrite = true;
            bar.PasteEntryTo(Card(image.Id), io, false);
            check("changed", io.Pastes == 2 && signals == 2 && io.Value.StartsWith("image:")
                && bar.FeedbackLabel.Text.Contains("切换"));
            io.LoseFocusOnWrite = false;
            io.State = PasteDestination.Elevated;
            bar.PasteEntryTo(Card(rich.Id), io, false);
            check("elevated", io.Pastes == 2 && signals == 2 && bar.FeedbackLabel.Text.Contains("权限")
                && store.Get(rich.Id)!.UseCount == rich.UseCount + 3);
            io.Refuse = true;
            bar.PasteEntryTo(Card(rich.Id), io, false);
            check("busy", io.Pastes == 2 && signals == 2 && store.Get(rich.Id)!.UseCount == rich.UseCount + 3
                && bar.FeedbackLabel.Text.Contains("没能写入"));
            io.Refuse = false;
            store.ClearOriginal(image.Id);
            var writes = io.Writes;
            bar.PasteEntryTo(Card(image.Id), io, false);
            check("missingImage", io.Writes == writes && io.Pastes == 2 && bar.FeedbackLabel.Text.Contains("原图"));
            bar.ApplySettings(bar._settings with { BarPinned = false });
            bar.PasteEntry(Card(rich.Id));
            check("unpinned", !bar.IsVisible && io.Writes == writes + 1 && io.Pastes == 2
                && signals == 2 && notice.Contains("手动粘贴"));
        }
        finally
        {
            bar.Close();
        }
    }
}

public partial class LibraryWindow
{
    internal static async Task ProbeDelivery(AppShell shell, Entry rich, Entry image, Action<string, bool> check)
    {
        var io = new PasteFixture { State = PasteDestination.Unavailable };
        var store = shell.Store;
        var other = store.Append("other", "fixture", DateTimeOffset.UtcNow);
        var before = store.Get(image.Id)!.UseCount;
        var window = new LibraryWindow(store, io, shell.Images, _ => throw new NotSupportedException(), shell.Icons)
        {
            Paster = new SelectionCapture(io), PasteTarget = io, ShowActivated = false,
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            window.EntryList.SelectedItems.Clear();
            foreach (var id in new[] { rich.Id, image.Id, other.Id })
                window.EntryList.SelectedItems.Add(window._items.Single(row => row.Id == id));
            window.PasteAll();
            check("batch", io.Pastes == 0 && io.Value == "formatted\r\nother" && window.ToastText.Text.Contains("跳过 1 张")
                && store.Get(image.Id)!.UseCount == before && store.Get(other.Id)!.UseCount == 1);
            io.State = PasteDestination.Ready;
            window.PasteAll();
            check("batchRetry", io.Pastes == 1 && io.Value == "formatted\r\nother"
                && store.Get(image.Id)!.UseCount == before && store.Get(other.Id)!.UseCount == 2);
        }
        finally
        {
            window.Close();
        }
    }
}

internal partial class ReverseInputWindow
{
    internal static async Task ProbeIncompleteDelivery(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var backend = new LiteralDelivery();
        var window = new ReverseInputWindow(
            shell.Settings with { AutoCopyTranslation = false, TranslationBackend = TranslationBackendKind.Free },
            () => backend, new ReversePaste(io, new SelectionCapture(io)), () => { }, _ => { });
        try
        {
            window.Pin();
            window.OpenAt(new ScreenPoint(150, 150));
            window.Activate();
            window.InputBox.Focus();
            window.InputBox.Text = "周五\n注：不要部署。";
            window.EnterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            for (var i = 0; i < 100 && window._inFlight is not null; i++) await Task.Delay(20);
            check("partialReverse", window._session.Status == ReverseInputStatus.Failed
                && window.ErrorBar.IsVisible && window.ErrorBar.Message.Contains("不完整")
                && !window._session.WantCommit && window._session.SettledOutput is null
                && io.Writes == 0 && io.Pastes == 0);
            window.EnterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            for (var i = 0; i < 100 && window._inFlight is not null; i++) await Task.Delay(20);
            const string expected = LiteralDelivery.First + LiteralDelivery.Note;
            check("completeReverse", window._session.SettledOutput == expected && !window.ErrorBar.IsVisible
                && io.Writes == 1 && io.Value == expected && io.Pastes == 0);
        }
        finally { window.CloseForGood(); }
    }

    internal static async Task ProbeDelivery(AppShell shell, Action<string, bool> check)
    {
        var io = new PasteFixture();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ReverseInputWindow(shell.Settings with { AutoCopyTranslation = false },
            () => new WholeTextBackend((_, _) => reply.Task), new ReversePaste(io, new SelectionCapture(io)),
            () => { }, _ => { });
        try
        {
            window.Pin();
            window.OpenAt(new ScreenPoint(150, 150));
            window.Activate();
            window.InputBox.Focus();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            window.InputBox.Text = "fixture";
            window.EnterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var pending = window._session.WantCommit;
            io.OtherCopy();
            reply.SetResult("translated");
            for (var i = 0; i < 80 && window._session.SettledOutput is null; i++) await Task.Delay(50);
            check("active", window.IsActive);
            check("pending", pending);
            check("settled", window._session.SettledOutput == "translated");
            check("reverse", pending && window._session.SettledOutput == "translated"
                && io.Value == "newer" && io.Writes == 0 && io.Pastes == 0 && window.HintText.Text.Contains("新内容"));
            window.EnterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            check("retry", io.Writes == 1 && io.Pastes == 0 && io.Value == "translated" && window._pendingRestore is null);
        }
        finally
        {
            reply.TrySetResult("");
            window.CloseForGood();
        }
    }
}
#endif
