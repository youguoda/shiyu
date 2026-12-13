using Shiyu.Windows;

namespace Shiyu.Windows.Tests;

/// <summary>
/// 注册表贯穿本次运行。退役后拒绝新注册（O-43），退役前的测试用替身占键。
/// </summary>
public sealed class HotkeyRegistryTests
{
    [Fact]
    public void A_long_lived_registry_wraps_application_ids_without_reusing_a_held_id()
    {
        using var window = new MessageWindow();
        var owned = new HashSet<int>();
        using var registry = new HotkeyRegistry(window,
            (_, id, _, _) => id is >= 0 and <= 0xBFFF && owned.Add(id),
            (_, id) => owned.Remove(id));
        Assert.Null(registry.Register(new Hotkey(HotkeyModifiers.Control, 'J', "常驻"), () => { }));
        var permanent = Assert.Single(owned);
        var escape = new Hotkey(HotkeyModifiers.None, 0x1B, "关闭面板");

        for (var i = 0; i < 0xC000; i++)
        {
            using var scope = registry.TryRegisterScoped(escape, () => { });
            Assert.NotNull(scope);
        }

        Assert.Equal(permanent, Assert.Single(owned));
    }

    [Fact]
    public void Registering_after_dispose_throws()
    {
        using var window = new MessageWindow();
        var registry = new HotkeyRegistry(window);
        registry.Dispose();

        Assert.Throws<ObjectDisposedException>(() => registry.Register(
            new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x5A, "测试"),
            () => { }));
    }

    [Fact]
    public void Scoped_registration_after_dispose_throws()
    {
        using var window = new MessageWindow();
        var registry = new HotkeyRegistry(window);
        registry.Dispose();

        Assert.Throws<ObjectDisposedException>(() => registry.TryRegisterScoped(
            new Hotkey(HotkeyModifiers.None, 0x1B, "关闭面板"),
            () => { }));
    }

    [Fact]
    public void Dispose_is_idempotent()
    {
        using var window = new MessageWindow();
        var registry = new HotkeyRegistry(window);
        registry.Dispose();
        registry.Dispose();
    }
}
