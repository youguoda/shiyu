using Shiyu.Core;

namespace Shiyu.Core.Tests;

// Exercise the settings transaction without any platform registration.
// The fake deliberately fires callbacks during acquisition and release.
public sealed class LiveHotkeyTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private string Path => System.IO.Path.Combine(_directory.Path, "settings.json");
    private readonly SettingsStore _store = new(new AppSettings());
    private readonly Dictionary<string, Action> _keys = [];
    private readonly List<HotkeyAction> _events = [];
    private readonly HashSet<string> _denied = [];
    private readonly List<string> _attempts = [];

    public void Dispose() => _directory.Dispose();

    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private IDisposable? Register(HotkeyBinding binding, Action callback)
    {
        var key = binding.Spec.ToString();
        _attempts.Add(key);
        if (_denied.Contains(key)) return null;
        _keys.Add(key, callback);
        callback();
        return new Lease(() =>
        {
            Assert.True(_keys.Remove(key));
            callback();
        });
    }

    private IReadOnlyList<string> Start() => _store.AttachHotkeys(Register,
        Enum.GetValues<HotkeyAction>().ToDictionary(a => a, a => new Action(() => _events.Add(a))));

    [Fact]
    public void Menu_combinations_only_describe_committed_and_registered_actions()
    {
        Assert.Empty(_store.RegisteredHotkeys());
        _denied.Add("Win+Alt+V");
        Assert.Single(Start());
        var initial = _store.RegisteredHotkeys();
        Assert.DoesNotContain(HotkeyAction.QuickBar, initial.Keys);
        Assert.DoesNotContain(HotkeyAction.Library, initial.Keys);
        Assert.Equal(3, initial.Count);

        _store.Update(s => s with { QuickBarHotkey = "shift + control + k", ReverseInputHotkey = "" }, Path);
        var active = _store.RegisteredHotkeys();
        Assert.Equal("Ctrl+Shift+K", active[HotkeyAction.QuickBar]);
        Assert.DoesNotContain(HotkeyAction.ReverseInput, active.Keys);
        Assert.DoesNotContain(HotkeyAction.QuickBar, initial.Keys);

        Assert.Throws<SettingsSaveException>(() => _store.Update(
            s => s with { QuickBarHotkey = "Win+Alt+V" }, Path));
        Assert.Equal("Ctrl+Shift+K", _store.RegisteredHotkeys()[HotkeyAction.QuickBar]);
        _store.Update(s => s with { QuickBarHotkey = s.CaptureHotkey, CaptureHotkey = s.QuickBarHotkey }, Path);
        var swapped = _store.RegisteredHotkeys();
        Assert.Equal("Win+Alt+Z", swapped[HotkeyAction.QuickBar]);
        Assert.Equal("Ctrl+Shift+K", swapped[HotkeyAction.CaptureSelection]);
    }

    [Fact]
    public void New_reservations_and_retired_callbacks_are_silent_even_during_broadcast()
    {
        Assert.Equal(HotkeyStatus.Unverified, _store.HotkeyStatusFor(HotkeyAction.QuickBar));
        Assert.Empty(Start());
        Assert.Throws<InvalidOperationException>(() => Start());
        var old = _store.Current.QuickBarHotkey;
        var retired = _keys[old];
        var baseline = OnboardingHotkeys.From(_store.Current);
        var answer = baseline with { QuickBar = "Ctrl+J", TakeOverWinV = true };
        _store.Changed += saved =>
        {
            Assert.True(saved.TakeOverWinV);
            Assert.Equal(saved.QuickBarHotkey, AppSettings.Load(Path).QuickBarHotkey);
            Assert.Equal(HotkeyStatus.Active, _store.HotkeyStatusFor(HotkeyAction.QuickBar));
            _keys[saved.QuickBarHotkey]();
            retired();
        };
        _store.Update(latest => answer.ApplyTo(latest, baseline), Path);
        Assert.DoesNotContain(old, _keys.Keys);
        Assert.Equal([HotkeyAction.QuickBar], _events);
    }

    [Fact]
    public void Editing_one_guide_field_preserves_concurrent_changes_and_reuses_swapped_keys()
    {
        Assert.Empty(Start());
        var baseline = OnboardingHotkeys.From(_store.Current);
        var answer = baseline with { QuickBar = null };
        _attempts.Clear();
        _store.Update(s => s with { TakeOverWinV = true, BarPinned = true }, Path);
        Assert.Empty(_attempts);
        _store.Update(s => s with { CaptureHotkey = s.QuickBarHotkey, QuickBarHotkey = s.CaptureHotkey }, Path);
        Assert.Empty(_attempts);
        _keys[baseline.QuickBar!]();
        _keys[baseline.Capture!]();
        _store.Update(s => answer.ApplyTo(s, baseline), Path);
        Assert.Equal(HotkeyStatus.Unset, _store.HotkeyStatusFor(HotkeyAction.QuickBar));
        Assert.Equal(baseline.QuickBar, _store.Current.CaptureHotkey);
        Assert.True(_store.Current.TakeOverWinV && _store.Current.BarPinned);
        Assert.Equal([HotkeyAction.CaptureSelection, HotkeyAction.QuickBar], _events);
    }

    [Fact]
    public void A_partial_conflict_rolls_back_without_sending_any_action_or_notification()
    {
        Assert.Empty(Start());
        var initial = _store.Current;
        initial.Save(Path);
        var before = File.ReadAllBytes(Path);
        int changes = 0;
        _store.Changed += _ => changes++;
        _denied.Add("Ctrl+K");
        var error = Assert.Throws<SettingsSaveException>(() => _store.Update(s => s with
        {
            CaptureHotkey = "Ctrl+J", QuickBarHotkey = "Ctrl+K", TakeOverWinV = true,
        }, Path));
        Assert.Contains(initial.QuickBarHotkey, error.Message);
        Assert.DoesNotContain("Ctrl+J", _keys.Keys);
        Assert.Equal(0, changes);
        Assert.Same(initial, _store.Current);
        Assert.Equal(before, File.ReadAllBytes(Path));
        _keys[initial.CaptureHotkey]();
        Assert.Equal([HotkeyAction.CaptureSelection], _events);
    }

    [Fact]
    public void Failed_initial_registration_and_unset_actions_get_different_recovery_messages()
    {
        _denied.Add(_store.Current.CaptureHotkey);
        _denied.Add("Ctrl+K");
        Assert.Contains("划词翻译", Assert.Single(Start()));
        _attempts.Clear();
        var failed = Assert.Throws<SettingsSaveException>(() => _store.Update(s => s with { CaptureHotkey = "Ctrl+K" }, Path));
        var unset = Assert.Throws<SettingsSaveException>(() => _store.Update(s => s with { LibraryHotkey = "Ctrl+K" }, Path));
        Assert.Contains("仍无可用", failed.Message);
        Assert.Contains("未设置", unset.Message);
        Assert.Equal(HotkeyStatus.Unavailable, _store.HotkeyStatusFor(HotkeyAction.CaptureSelection));
        Assert.Equal(HotkeyStatus.Unset, _store.HotkeyStatusFor(HotkeyAction.Library));
        var guide = OnboardingHotkeys.From(_store.Current);
        _store.Update(s => (guide with { Capture = "Ctrl+J" }).ApplyTo(s, guide), Path);
        Assert.Equal(["Ctrl+K", "Ctrl+K", "Ctrl+J"], _attempts);
        Assert.Equal(HotkeyStatus.Active, _store.HotkeyStatusFor(HotkeyAction.CaptureSelection));
        Assert.Empty(_events);
    }

    [Fact]
    public void Invalid_candidate_cannot_acquire_or_write_anything()
    {
        Assert.Empty(Start());
        _attempts.Clear();
        var error = Assert.Throws<SettingsSaveException>(() =>
            _store.Update(s => s with { LibraryHotkey = s.CaptureHotkey }, Path));
        Assert.Contains("已保留", error.Message);
        Assert.Empty(_attempts);
        Assert.False(File.Exists(Path));
        Assert.Empty(_events);
    }
}
