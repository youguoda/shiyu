#if DEBUG
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

internal partial class ResultEditorWindow
{
    internal void ProbeCloseDiscard()
    {
        Close();
        if (CloseChoice.IsVisible)
        {
            Discard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
    }

    // 模型与剪贴板均在内存中，所有事件只投给自己的控件。
    internal static async void ProbeResultEditor()
    {
        var directory = DebugOverrides.ProbeDirectory!;
        var log = new StringBuilder();
        string? copied = null;
        var requests = new List<string>();
        var configured = false;
        var settings = new AppSettings { BackendBaseUrl = "https://fixture.invalid", BackendModel = "local" }.WithApiKey("fixture");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<string> Answer(ModelRequest request, [EnumeratorCancellation] CancellationToken cancel)
        {
            requests.Add(request.UserContent);
            if (request.UserContent == "slow")
            {
                yield return "partial";
                await release.Task;
                late.TrySetResult();
                yield return "late";
                yield break;
            }
            if (request.UserContent == "empty") yield break;
            if (request.UserContent == "broken")
            {
                yield return "incomplete";
                throw new TranslationFailedException("fixture error");
            }
            await Task.Yield();
            cancel.ThrowIfCancellationRequested();
            yield return request.UserContent == "rate limit" ? "限流" : "限制请求频率";
        }

        var window = new ResultEditorWindow("原始回答", [], new Actions(
            text => { copied = text; return true; }, () => new ExclusionPolicy(),
            () => configured ? settings : null, _ => new StreamingModelAdapter(Answer), () => { }));
        static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var editor = window.Editor;
            editor.Text = "请解释 rate limit 的含义";
            editor.Select(4, 10);
            Click(window.Copy);
            log.AppendLine($"local={copied == "rate limit" && requests.Count == 0 && !window.Explain.IsEnabled && window.Configure.IsVisible}");
            configured = true;
            window.Refresh();
            var first = window.Snapshot();
            await window.ExplainAsync();
            log.AppendLine($"selected={requests.SequenceEqual(["rate limit"]) && editor.Text == "限流" && !editor.IsReadOnly}");
            editor.Text = "接口限流";
            editor.Select(2, 2);
            var second = window.Snapshot();
            await window.ExplainAsync();
            log.AppendLine($"nested={requests.SequenceEqual(["rate limit", "限流"]) && editor.Text == "限制请求频率"}");
            Click(window.Previous);
            var restored = window.Snapshot() == second;
            Click(window.Previous);
            log.AppendLine($"back={restored && window.Snapshot() == first}");
            window.Navigate(1);
            var preserved = window.Snapshot() == second && requests.Count == 2;
            Click(window.Previous);
            window.Close();
            var protectedDraft = window.IsVisible && window.CloseChoice.IsVisible && App.ModifiedWindowCount() == 1;
            Click(window.KeepEditing);
            log.AppendLine($"recover={preserved && protectedDraft && !window.CloseChoice.IsVisible && window.Snapshot() == first}");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            App.RenderToPng((FrameworkElement)window.Content, Path.Combine(directory, "result-editor.png"));

            editor.Text = "empty";
            await window.ExplainAsync();
            log.AppendLine($"empty={editor.Text == "empty" && !editor.IsReadOnly}");
            editor.Text = "slow";
            var slow = window.ExplainAsync();
            for (var i = 0; i < 100 && editor.Text != "partial"; i++) await Task.Delay(20);
            Click(window.Explain);
            var stopped = !editor.IsReadOnly && editor.Text == "partial";
            editor.Text = "edited";
            release.TrySetResult();
            await slow;
            Click(window.Copy);
            log.AppendLine($"stop={stopped && late.Task.IsCompleted && copied == "edited" && editor.Text == "edited"}");
            var stoppedIndex = window._trail.Current;
            Click(window.Previous);
            window.Navigate(stoppedIndex);
            log.AppendLine($"stopLabel={window.Heading.Text.Contains("未完成") && editor.Text == "edited"}");
            editor.Text = "broken";
            await window.ExplainAsync();
            log.AppendLine($"broken={window.Heading.Text.Contains("未完成") && editor.Text == "incomplete" && !editor.IsReadOnly}");

            var before = requests.Count;
            editor.Text = "alpha beta";
            editor.Select(0, 5);
            settings = settings with { BackendModel = "other" };
            await window.ExplainAsync();
            var ask = requests.Count == before && window.Explain.Content is "确认发送"
                && window.Destination.Text.Contains("fixture.invalid") && window.Destination.Text.Contains("other");
            var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            editor.RaiseEvent(escape);
            log.AppendLine($"dismissTarget={escape.Handled && requests.Count == before && window.Explain.Content is "解释选中"}");
            await window.ExplainAsync();
            editor.Select(6, 4);
            await window.ExplainAsync();
            var changed = requests.Count == before && window.Explain.Content is "确认发送";
            await window.ExplainAsync();
            log.AppendLine($"switch={ask && changed && requests.Count == before + 1 && requests.Last() == "beta"}");

            editor.Text = string.Join(Environment.NewLine, Enumerable.Range(1, 100).Select(i => $"paragraph {i}"));
            editor.Select(editor.Text.IndexOf("paragraph 33", StringComparison.Ordinal), 12);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            editor.ScrollToVerticalOffset(600);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var offset = editor.VerticalOffset;
            await window.ExplainAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Click(window.Previous);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            log.AppendLine($"scroll={offset > 0 && Math.Abs(offset - editor.VerticalOffset) <= 2 && editor.SelectedText == "paragraph 33"}");
        }
        catch (Exception failure)
        {
            // expected: 脚本按缺失的步骤报错；不记录任何模型正文。
            log.AppendLine($"error={failure.GetType().Name}");
        }
        finally
        {
            release.TrySetResult();
            window.ProbeCloseDiscard();
            File.WriteAllText(Path.Combine(directory, "result-editor.log"), log.ToString());
        }
    }
}
#endif
