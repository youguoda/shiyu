using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// The badge: a small, brief offer to translate what was just copied.
///
/// It must never take focus. The user is in the middle of something in another
/// application — their selection, their caret, their keyboard — and a window
/// that steals any of that is worse than no badge at all.
/// </summary>
public partial class BadgeWindow : Window
{
    // The hold is what the spec calls "one to two seconds"; the fade-out goes
    // through Motion, the app-wide motion system (ticket 05). The fade-in is
    // deliberately absent: WPF skips compositing a layered window whose
    // current surface is fully transparent, so an opacity animation starting
    // at 0 never gets its first tick and the badge stays invisible forever —
    // found during human acceptance of ticket 04; the same frozen-clock
    // behaviour as the ListSpike finding.
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(2000);

    private readonly DispatcherTimer _dismiss;
    private string _text = string.Empty;
    private string? _sourceApp;

    /// <summary>Raised when the user takes up the offer.</summary>
    public event Action<string, string?>? Accepted;

    /// <summary>
    /// 徽标未被点击就淡出。划词模式借走的剪贴板挂在这扇窗上——没人点击，
    /// 就该在它消失的那一刻还回去（票 37）。
    /// </summary>
    public event Action? Dismissed;

    public BadgeWindow()
    {
        InitializeComponent();

        _dismiss = new DispatcherTimer { Interval = Hold };
        _dismiss.Tick += (_, _) =>
        {
            _dismiss.Stop();
            FadeAway();
        };

        // Hovering is the user saying "wait, I am reading this" — so stop the
        // clock rather than pulling it away mid-decision.
        MouseEnter += (_, _) => _dismiss.Stop();
        MouseLeave += (_, _) => { if (IsVisible) _dismiss.Start(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // WPF's ShowActivated=false covers the initial show. WS_EX_NOACTIVATE
        // covers everything after it — clicking the badge must not pull focus
        // away from whatever the user is typing in.
        TransientWindow.MakeNonActivating(new WindowInteropHelper(this).Handle, ZBand.Topmost);
    }

    /// <summary>Shows the badge beside the cursor for the given text.</summary>
    public void Offer(string text, string? sourceApp = null)
    {
        _text = text;
        _sourceApp = sourceApp;

        _dismiss.Stop();
        Motion.CancelFade(this);

        // Full opacity immediately — a fade-in starting from 0 never renders
        // (see field notes above). The fade-out below is the one that works,
        // because it starts from a painted surface.
        Opacity = 1;

        // Shown before measuring: the size is not known until it has been laid
        // out, and the placement arithmetic needs it.
        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        MoveBeside(ScreenGeometry.CursorPosition());

        _dismiss.Start();
    }

    private void MoveBeside(ScreenPoint cursor)
    {
        var monitor = ScreenGeometry.LayoutAt(cursor);
        var handle = new WindowInteropHelper(this).Handle;
        var placed = BadgePlacement.Place(cursor, monitor.PixelsX(ActualWidth),
            monitor.PixelsY(ActualHeight), monitor.Work);

        // A global surface: the badge is summoned by copies anywhere and
        // relies on the topmost band to be seen at all.
        TransientWindow.MoveTo(handle, placed, ZBand.Topmost);
    }

    private void OnClicked(object sender, MouseButtonEventArgs e)
    {
        if (!IsVisible) return;
        _dismiss.Stop();
        Motion.CancelFade(this);
        Hide();
        Accepted?.Invoke(_text, _sourceApp);
    }

    internal void DismissNow()
    {
        if (!IsVisible) return;
        _dismiss.Stop();
        Motion.CancelFade(this);
        _text = string.Empty;
        _sourceApp = null;
        Hide();
        Dismissed?.Invoke();
    }

    private void FadeAway() => Motion.FadeOut(this, DismissNow);

    /// <summary>Lets the application close it for real on shutdown.</summary>
    public void CloseForGood()
    {
        _dismiss.Stop();
        Motion.CancelFade(this);
        Close();
    }
}
