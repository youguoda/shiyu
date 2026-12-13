using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App.Tests;

// WPF allows only one Application per process. Run all component tests on
// one STA, isolated from the non-WPF tests, without starting Shiyu.App.App.
[CollectionDefinition(nameof(StaHost), DisableParallelization = true)]
public sealed class StaCollection : ICollectionFixture<StaHost>;

public sealed class StaHost : IAsyncLifetime
{
    private readonly TaskCompletionSource<Dispatcher> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task InitializeAsync()
    {
        var thread = new Thread(Dispatch) { Name = "Shiyu offscreen controls", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await _ready.Task.WaitAsync(Timeout);
    }

    private void Dispatch()
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(ThemeManager.BuildValues(DesignTokens.Light));
            foreach (var file in new[] { "Themes/Controls.xaml", "Assets/BrandMark.xaml" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/Shiyu.App;component/" + file, UriKind.Relative),
                });
            _ready.SetResult(app.Dispatcher);
            // The plain Application owns this loop, so Shutdown also ends
            // the STA. No StartupUri, app startup module or window is used.
            app.Run();
            _closed.SetResult();
        }
        catch (Exception failure)
        {
            if (!_ready.TrySetException(failure)) _closed.TrySetException(failure);
        }
    }

    public async Task Run(Action test)
    {
        var dispatcher = await _ready.Task;
        await dispatcher.InvokeAsync(() =>
        {
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            Assert.Empty(Application.Current.Windows.Cast<Window>());
            try { test(); }
            finally { ThemeManager.ApplyContentSize(ContentFontSize.Standard, DesignTokens.Light); }
            Assert.Empty(Application.Current.Windows.Cast<Window>());
        }).Task.WaitAsync(Timeout);
    }

    public async Task DisposeAsync()
    {
        if (_ready.Task.IsCompletedSuccessfully)
        {
            var dispatcher = await _ready.Task;
            await dispatcher.InvokeAsync(() => Application.Current.Shutdown()).Task.WaitAsync(Timeout);
            await _closed.Task.WaitAsync(Timeout);
        }
    }

    internal static void Layout(FrameworkElement element, double width)
    {
        element.Measure(new Size(width, double.PositiveInfinity));
        element.Arrange(new Rect(0, 0, width, element.DesiredSize.Height));
        element.UpdateLayout();
        Assert.Null(PresentationSource.FromVisual(element));
    }

    internal static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T element) yield return element;
            foreach (var nested in Visuals<T>(child)) yield return nested;
        }
    }
}
