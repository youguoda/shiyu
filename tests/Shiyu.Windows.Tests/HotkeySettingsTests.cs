using Shiyu.Core;

namespace Shiyu.Windows.Tests;

/// <summary>只向自己的隐藏窗口送合成消息；注册和注销均由内存表接手。</summary>
public sealed class HotkeySettingsTests : IDisposable
{
    private readonly MessageWindow _window = new();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("shiyu-keys-");
    private string Path => System.IO.Path.Combine(_directory.FullName, "settings.json");
    private readonly Dictionary<int, HotkeySpec> _owned = [];
    private readonly HashSet<HotkeySpec> _busy = [];
    private readonly List<HotkeyAction> _pressed = [];
    private readonly List<string> _calls = [];
    private readonly HotkeyRegistry _registry;
    private readonly SettingsStore _store = new(new AppSettings());

    public HotkeySettingsTests()
    {
        _registry = new HotkeyRegistry(_window, Register, Unregister);
        _store.Current.Save(Path);
    }

    public void Dispose()
    {
        _registry.Dispose();
        _window.Dispose();
        _directory.Delete(recursive: true);
    }

    private bool Register(IntPtr window, int id, uint modifiers, uint key)
    {
        var spec = new HotkeySpec((HotkeyModifier)(modifiers & ~(uint)HotkeyModifiers.NoRepeat), (char)key);
        _calls.Add("+" + spec);
        return !_busy.Contains(spec) && !_owned.ContainsValue(spec) && _owned.TryAdd(id, spec);
    }

    private void Unregister(IntPtr window, int id)
    {
        _calls.Add("-" + _owned[id]);
        _owned.Remove(id);
    }

    private IReadOnlyList<string> Start()
    {
        var actions = Enum.GetValues<HotkeyAction>().ToDictionary(
            action => action, action => new Action(() => _pressed.Add(action)));
        var warnings = _store.AttachHotkeys(_registry.TryRegisterBinding, actions);
        _calls.Clear();
        return warnings;
    }

    private void Press(string combination)
    {
        var id = _owned.Single(pair => pair.Value == HotkeySpec.Parse(combination)).Key;
        NativeMethods.SendMessage(_window.Handle, NativeMethods.WmHotkey, id, 0);
    }

    [Fact]
    public void Guide_and_settings_distinguish_an_unverified_key_from_a_failed_or_active_registration()
    {
        const HotkeyAction action = HotkeyAction.QuickBar;
        Assert.Equal(HotkeyStatus.Unverified, _store.HotkeyStatusFor(action));
        _busy.Add(HotkeySpec.Parse(_store.Current.QuickBarHotkey)!);
        Assert.Single(Start());
        Assert.Equal(HotkeyStatus.Unavailable, _store.HotkeyStatusFor(action));
        Assert.Equal(HotkeyStatus.Active, _store.HotkeyStatusFor(HotkeyAction.CaptureSelection));
        Assert.Equal(HotkeyStatus.Unset, _store.HotkeyStatusFor(HotkeyAction.Library));
        _store.Update(s => s with { QuickBarHotkey = "Ctrl+J" }, Path);
        Assert.Equal(HotkeyStatus.Active, _store.HotkeyStatusFor(action));
        _busy.Add(HotkeySpec.Parse("Ctrl+K")!);
        Assert.Throws<SettingsSaveException>(() => _store.Update(s => s with { QuickBarHotkey = "Ctrl+K" }, Path));
        Assert.Equal(HotkeyStatus.Active, _store.HotkeyStatusFor(action));
        Assert.Equal("Ctrl+J", _store.Current.QuickBarHotkey);
        _store.Update(s => s with { QuickBarHotkey = "" }, Path);
        Assert.Equal(HotkeyStatus.Unset, _store.HotkeyStatusFor(action));
    }

    [Fact]
    public void A_duplicate_configured_combination_is_only_active_for_its_registered_owner()
    {
        var duplicate = _store.Current.CaptureHotkey;
        _store.Update(s => s with { QuickBarHotkey = duplicate }, Path);
        Assert.NotEmpty(Start());
        Assert.Equal(HotkeyStatus.Active, _store.HotkeyStatusFor(HotkeyAction.CaptureSelection));
        Assert.Equal(HotkeyStatus.Unavailable, _store.HotkeyStatusFor(HotkeyAction.QuickBar));
    }

    [Fact]
    public void Occupied_replacement_never_releases_the_original_or_publishes_the_failed_settings()
    {
        Start();
        var old = _store.Current;
        var broadcasts = 0;
        _store.Changed += _ => broadcasts++;
        _busy.Add(HotkeySpec.Parse("Ctrl+J")!);

        var failure = Record.Exception(() => _store.Update(s => s with { CaptureHotkey = "Ctrl+J" }, Path));

        Assert.Equal(["+Ctrl+J"], _calls);
        Assert.Same(old, _store.Current);
        Assert.Equal(old.CaptureHotkey, AppSettings.Load(Path).CaptureHotkey);
        Assert.Equal(0, broadcasts);
        Press(old.CaptureHotkey);
        Assert.Equal([HotkeyAction.CaptureSelection], _pressed);
        var error = Assert.IsType<SettingsSaveException>(failure);
        Assert.Contains("划词翻译", error.Message);
        Assert.Contains("Ctrl+J", error.Message);
        Assert.Contains(old.CaptureHotkey, error.Message);
        Assert.Contains("保留", error.Message);
    }

    [Fact]
    public void Geometry_preferences_and_WinV_do_not_touch_registered_keys_or_scoped_Escape()
    {
        Start();
        using var escape = _registry.TryRegisterScoped(new Hotkey(HotkeyModifiers.None, 0x1B, "关闭面板"), () => { });
        Assert.NotNull(escape);
        _calls.Clear();

        _store.Update(s => s with { BarWidth = 400, PanelWidth = 480, ReverseWidth = 500 }, Path);
        _store.Update(s => s with { BarPinned = true, TakeOverWinV = true }, Path);

        Assert.Empty(_calls);
        Assert.True(_store.Current.TakeOverWinV);
        escape.Dispose();
        Assert.Single(_calls);
    }

    [Fact]
    public void A_conflict_halfway_through_onboarding_discards_only_the_new_reservations()
    {
        Start();
        var old = _store.Current;
        _busy.Add(HotkeySpec.Parse("Ctrl+K")!);

        var failure = Assert.Throws<SettingsSaveException>(() => _store.Update(s => s with
        {
            CaptureHotkey = "Ctrl+J", QuickBarHotkey = "Ctrl+K", TakeOverWinV = true,
        }, Path));

        Assert.Contains("快速粘贴", failure.Message);
        Assert.Equal(["+Ctrl+J", "+Ctrl+K", "-Ctrl+J"], _calls);
        Assert.Same(old, _store.Current);
        Assert.False(AppSettings.Load(Path).TakeOverWinV);
        Press(old.CaptureHotkey);
        Press(old.QuickBarHotkey);
        Assert.Equal([HotkeyAction.CaptureSelection, HotkeyAction.QuickBar], _pressed);
    }

    [Fact]
    public void Write_failure_releases_the_reservation_and_a_retry_commits_before_broadcast()
    {
        Start();
        var old = _store.Current;
        _store.Changed += s => Press(s.ClipboardTranslateHotkey);
        static AppSettings Change(AppSettings s) => s with { ClipboardTranslateHotkey = "Ctrl+J" };

        // 父路径是文件，无法建目录；不依赖锁争用或计时。
        Assert.Throws<SettingsSaveException>(() => _store.Update(Change, System.IO.Path.Combine(Path, "child.json")));
        Assert.Equal(["+Ctrl+J", "-Ctrl+J"], _calls);
        Assert.Same(old, _store.Current);
        Assert.Empty(_pressed);
        Press(old.ClipboardTranslateHotkey);
        _calls.Clear();

        _store.Update(Change, Path);

        Assert.Equal(["+Ctrl+J", "-" + old.ClipboardTranslateHotkey], _calls);
        Assert.Equal("Ctrl+J", AppSettings.Load(Path).ClipboardTranslateHotkey);
        Assert.Equal([HotkeyAction.ClipboardTranslate, HotkeyAction.ClipboardTranslate], _pressed);
    }

    [Fact]
    public void External_swap_and_reset_reuse_owned_combinations_but_change_the_routing()
    {
        Start();
        var old = _store.Current;
        var imported = old with
        {
            QuickBarHotkey = old.CaptureHotkey,
            CaptureHotkey = old.QuickBarHotkey,
            ReverseInputHotkey = "alt+windows+q",
        };

        _store.Update(_ => imported, Path);
        Press(old.QuickBarHotkey);
        Press(old.CaptureHotkey);
        _store.Update(_ => old, Path);
        Press(old.QuickBarHotkey);

        Assert.Empty(_calls);
        Assert.Equal([HotkeyAction.CaptureSelection, HotkeyAction.QuickBar, HotkeyAction.QuickBar], _pressed);
    }

    [Fact]
    public void Clearing_a_hotkey_keeps_scoped_Escape_and_a_failed_reenable_does_not_invent_an_old_key()
    {
        Start();
        using var escape = _registry.TryRegisterScoped(new Hotkey(HotkeyModifiers.None, 0x1B, "关闭面板"), () => { });
        Assert.NotNull(escape);
        _calls.Clear();
        var old = _store.Current.ReverseInputHotkey;
        _store.Update(s => s with { ReverseInputHotkey = "" }, Path);
        _busy.Add(HotkeySpec.Parse(old)!);

        var failure = Assert.Throws<SettingsSaveException>(
            () => _store.Update(s => s with { ReverseInputHotkey = old }, Path));

        Assert.Equal(["-" + old, "+" + old], _calls);
        Assert.Contains("未设置", failure.Message);
        Assert.Empty(AppSettings.Load(Path).ReverseInputHotkey);
        escape.Dispose();
        Assert.DoesNotContain(_owned.Values, spec => spec.Key == 0x1B);
    }

    [Fact]
    public void An_external_duplicate_is_not_mistaken_for_a_conflict_with_another_application()
    {
        Start();
        var old = _store.Current;
        var failure = Assert.Throws<SettingsSaveException>(
            () => _store.Update(s => s with { LibraryHotkey = s.QuickBarHotkey }, Path));

        Assert.Empty(_calls);
        Assert.Same(old, _store.Current);
        Assert.Contains("快速粘贴", failure.Message);
        Assert.Contains("打开历史", failure.Message);
    }

    [Fact]
    public void A_startup_conflict_does_not_block_an_unrelated_edit_or_repeatedly_try_the_missing_key()
    {
        var old = _store.Current;
        _busy.Add(HotkeySpec.Parse(old.CaptureHotkey)!);
        var warning = Assert.Single(Start());
        Assert.Contains(old.CaptureHotkey, warning);
        Assert.Contains("划词翻译", warning);
        _store.Update(s => s with { BarWidth = 460 }, Path);
        _store.Update(s => s with { LibraryHotkey = "Ctrl+J" }, Path);
        _store.Update(s => s with { CaptureHotkey = "Ctrl+K" }, Path);

        Assert.Equal(["+Ctrl+J", "+Ctrl+K"], _calls);
        Press("Ctrl+J");
        Press("Ctrl+K");
        Assert.Equal([HotkeyAction.Library, HotkeyAction.CaptureSelection], _pressed);
    }

    [Fact]
    public void Onboarding_does_not_overwrite_an_external_key_or_WinV_change_when_clearing_the_other_key()
    {
        Start();
        var baseline = _store.Current;
        _store.Update(s => s with { QuickBarHotkey = "Ctrl+J", TakeOverWinV = true }, Path);
        _calls.Clear();

        var initial = OnboardingHotkeys.From(baseline);
        var answer = initial with { Capture = null };
        _store.Update(latest => answer.ApplyTo(latest, initial), Path);

        Assert.Equal(["-" + baseline.CaptureHotkey], _calls);
        var actual = AppSettings.Load(Path);
        Assert.True(actual.TakeOverWinV);
        Assert.Empty(actual.CaptureHotkey);
        Assert.Equal("Ctrl+J", actual.QuickBarHotkey);
        Press("Ctrl+J");
        Assert.Equal([HotkeyAction.QuickBar], _pressed);
    }
}
