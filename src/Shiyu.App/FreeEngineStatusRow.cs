using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 免费引擎的近况（评审 2026-10-16 F-14）：几行字，窗口开着时翻译一结束就跟着变。与翻译记录那一行
/// 同样上屏才订、下屏退订——<see cref="FreeEngineStatus.Shared"/> 是进程级的，订着不退会把整个设置窗留在内存里。
/// </summary>
internal sealed partial class FreeEngineStatusRow : TextBlock
{
    private readonly DispatcherTimer _expiry = new();
    private bool _watching;

    internal FreeEngineStatusRow()
    {
        TextWrapping = TextWrapping.Wrap;
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        SetResourceReference(LineHeightProperty, "Line.CaptionMulti");
        SetResourceReference(ForegroundProperty, "Brush.TextSecondary");
        _expiry.Tick += (_, _) =>
        {
            _expiry.Stop();
            Refresh();
        };
        Loaded += (_, _) => Watch(IsVisible);
        IsVisibleChanged += (_, _) => Watch(IsLoaded && IsVisible);
        Unloaded += (_, _) => Watch(false);
    }

    private void Watch(bool visible)
    {
        if (visible == _watching) return;
        _watching = visible;
        if (visible)
        {
            FreeEngineStatus.Shared.Changed += OnChanged;
            Refresh();
        }
        else
        {
            _expiry.Stop();
            FreeEngineStatus.Shared.Changed -= OnChanged;
        }
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Refresh);

    private void Refresh()
    {
        if (_watching && IsVisible) RenderStatus(FreeEngineStatus.Shared.Snapshot());
    }

    private void RenderStatus((IReadOnlyList<string> Lines, TimeSpan? RefreshAfter) status)
    {
        _expiry.Stop();
        Text = string.Join("\n", status.Lines);
        if (status.RefreshAfter is not { } remaining) return;

        // A single wake-up at the next route change. Re-read the clock on
        // expiry instead of assuming either service has actually recovered.
        _expiry.Interval = TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue));
        _expiry.Start();
    }
}
