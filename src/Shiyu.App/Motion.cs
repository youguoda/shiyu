using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// The only place a WPF animation is configured. The two curves and two
/// duration tiers live in Core's DesignTokens; when Windows asks for reduced
/// motion the factories return instant transitions, so every state change
/// stays visible with no movement anywhere.
///
/// Appearing and leaving are deliberately asymmetric, and not by taste: a
/// layered window whose current surface is fully transparent gets no
/// composition ticks (ticket 04's badge finding), so a fade-in from opacity 0
/// freezes forever. Windows therefore show at full opacity; leaving gets the
/// fade, starting from a painted surface that composites fine.
/// </summary>
internal static class Motion
{
    public static bool Allowed { get; private set; } = UiAnimation.Allowed();

    // One current transition per visual. Retargeting, recycling and closing
    // invalidate old completions. A dead visual must never be kept alive here.
    private static readonly ConditionalWeakTable<UIElement, Action> Pending = new();

    public static void SetPreference(bool allowed)
    {
        if (Allowed == allowed) return;
        Allowed = allowed;
        if (!allowed)
            foreach (var (element, finish) in Pending.ToArray()) Finish(element, finish);
    }

    public static void Track(UIElement element, Action finish) => Pending.AddOrUpdate(element, finish);
    public static void Cancel(UIElement element) => Pending.Remove(element);

    private static void Finish(UIElement element, Action finish)
    {
        if (!Pending.TryGetValue(element, out var current) || !ReferenceEquals(current, finish)) return;
        Cancel(element);
        finish();
    }

    public static void CancelFade(Window window)
    {
        Cancel(window);
        window.BeginAnimation(UIElement.OpacityProperty, null);
    }

    // A zero-duration animation still needs a composition tick. In reduced
    // motion the hide (and any associated cleanup) must finish synchronously.
    public static void FadeOut(Window window, Action hide)
    {
        if (!Allowed)
        {
            CancelFade(window);
            hide();
            return;
        }

        var fade = Fade(0);
        Track(window, hide);
        fade.Completed += (_, _) => Finish(window, hide);
        window.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    public static void Handover(UIElement element, double opacity, double offset)
    {
        var slide = element.RenderTransform as TranslateTransform;
        void Land()
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = opacity;
            if (slide is null) return;
            slide.BeginAnimation(TranslateTransform.XProperty, null);
            slide.X = offset;
        }

        if (!Allowed)
        {
            Cancel(element);
            Land();
            return;
        }

        Action finish = Land;
        Track(element, finish);
        var fade = Fade(opacity);
        fade.Completed += (_, _) => Finish(element, finish);
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        slide?.BeginAnimation(TranslateTransform.XProperty, Double(offset));
    }

    private static readonly IEasingFunction Standard = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction Feature = new QuinticEase { EasingMode = EasingMode.EaseOut };

    /// <summary>
    /// A fade to the given opacity. To-only, so an interrupted fade continues
    /// from wherever it currently is rather than snapping or stacking.
    /// </summary>
    public static DoubleAnimation Fade(double to, bool feature = false)
        => Double(to, feature);

    /// <summary>
    /// A size or offset change — the squeeze of a tray button, the slide of a
    /// handover. Same rules as <see cref="Fade"/>: one tier, one curve, zero
    /// when the system asks for stillness.
    /// </summary>
    public static DoubleAnimation Double(double to, bool feature = false)
    {
        var allowed = Allowed;

        return new DoubleAnimation
        {
            To = to,
            Duration = MotionPlan.Duration(allowed, feature),
            EasingFunction = allowed ? (feature ? Feature : Standard) : null,
        };
    }
}
