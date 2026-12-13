namespace Shiyu.Core;

/// <summary>引导「呼出」只提交相对这一屏初值改过的字段，保留期间在别处做的修改。</summary>
public sealed record OnboardingHotkeys(string? QuickBar, string? Capture, bool TakeOverWinV)
{
    public static OnboardingHotkeys From(AppSettings settings) => new(
        KeyMap.Combination(HotkeyAction.QuickBar, settings),
        KeyMap.Combination(HotkeyAction.CaptureSelection, settings),
        settings.TakeOverWinV);

    public AppSettings ApplyTo(AppSettings latest, OnboardingHotkeys baseline) => latest with
    {
        QuickBarHotkey = QuickBar == baseline.QuickBar ? latest.QuickBarHotkey : QuickBar ?? string.Empty,
        CaptureHotkey = Capture == baseline.Capture ? latest.CaptureHotkey : Capture ?? string.Empty,
        TakeOverWinV = TakeOverWinV == baseline.TakeOverWinV ? latest.TakeOverWinV : TakeOverWinV,
    };
}
