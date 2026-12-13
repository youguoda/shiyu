using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 首屏直接练习。首启时才可按需打开配置，显式保存后回到练习。
/// 重看仅提供本地练习和离线示例，不创建配置表单或写入完成标记。
/// </summary>
internal sealed partial class OnboardingWindow : Window
{
    private readonly SettingsStore _store;

    private AppSettings _baseline;

    /// <summary>真·首启（App 的入口）才用系统语言预选译文语言；重跑引导尊重已存的选择。</summary>
    private readonly bool _firstRun;

    private enum Page { Practice, Privacy, Hotkeys, Service, Example }
    private readonly PracticeView _practice;
    private readonly List<KeyCapRecorder> _recorders = [];
    private Page _page;
    private TextBlock _destination = null!;
    private bool _finished;
    private bool _completedMarked;

    private readonly ScrollViewer _body = new();
    private readonly TextBlock _stepLabel = new();
    private readonly TextBlock _saveError = new();
    private readonly Button _back = new() { Content = "返回练习", Padding = new Thickness(12, 4, 12, 4), Cursor = Cursors.Hand };
    private readonly Button _next = new() { Padding = new Thickness(16, 5, 16, 5), Cursor = Cursors.Hand };
    private readonly Button _example = new() { Content = "翻译示例", Padding = new Thickness(10, 3, 10, 3), Cursor = Cursors.Hand };

    // --- step editors' state ------------------------------------------------------

    private CheckBox? _recordImages;
    private CheckBox? _recordFiles;
    private readonly HashSet<string> _excludedApps = new(StringComparer.OrdinalIgnoreCase);
    private KeyCapRecorder? _quickRecorder;
    private KeyCapRecorder? _captureRecorder;
    private CheckBox? _winVSwitch;
    private OnboardingHotkeys _summonBaseline;
    private ItemState? _presetState;
    private PasswordBox? _keyBox;
    private ItemState? _languageState;

    // 预选不算同意，只有明确保存该页才会更改翻译方式。
    private Border? _freeCard;
    private Border? _ownCard;
    private TranslationBackendKind _backendChoice = TranslationBackendKind.OwnKey;
    private bool _savedLanguage;
    private readonly AppShell? _shell;

    public OnboardingWindow(SettingsStore store, bool firstRun = true, AppShell? shell = null)
    {
        _store = store;
        _baseline = store.Current;
        _summonBaseline = OnboardingHotkeys.From(_baseline);
        _firstRun = firstRun;
        _shell = shell;
        _practice = new PracticeView(firstRun);
        _practice.Privacy.Click += (_, _) => Navigate(Page.Privacy);
        _practice.Hotkeys.Click += (_, _) => Navigate(Page.Hotkeys);
        _practice.Service.Click += (_, _) => Navigate(Page.Service);

        Title = firstRun ? "欢迎使用拾语" : "拾语 · 重看教学";
        Width = Math.Min(560, SystemParameters.WorkArea.Width);
        MaxHeight = Math.Min(620, SystemParameters.WorkArea.Height);
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        FontFamily = (FontFamily)Application.Current.FindResource("Font.Ui");
        FontSize = (double)Application.Current.FindResource("Type.Body");
        SetResourceReference(TextElement.ForegroundProperty, "Brush.Text");

        // 票 19 spike 配方（与设置窗同一副）：系统窗框 + 客户区透明 + DWM
        // Mica；材质没被接受时回退到 Background 一档的不透明底。
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this)
                is System.Windows.Interop.HwndSource { CompositionTarget: { } target })
            {
                target.BackgroundColor = Colors.Transparent;
            }
        };
        Backdrop.Attach(this, () => BackdropKind.Mica, applied =>
        {
            if (!applied)
            {
                SetResourceReference(BackgroundProperty, "Brush.Background");
            }
        });

        BuildChrome();
        store.Changed += FollowSettings;
        Closed += (_, _) =>
        {
            store.Changed -= FollowSettings;
            _practice.Dispose();
        };

        // 关闭（X）也是完成：引导绝不该因为它没跑完而再来一次（§5.3）。
        Closing += (_, _) => MarkCompleted();
        PreviewKeyDown += OnWindowKeyDown;

        Navigate(Page.Practice);
        Loaded += (_, _) => _practice.Query.Focus();
    }

    // --- chrome ----------------------------------------------------------------------

    private void BuildChrome()
    {
        _body.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _body.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _body.Margin = new Thickness(24, 18, 24, 0);

        _stepLabel.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        _stepLabel.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextTertiary");

        _saveError.TextWrapping = TextWrapping.Wrap;
        _saveError.Visibility = Visibility.Collapsed;
        _saveError.Margin = new Thickness(24, 0, 24, 12);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_saveError, System.Windows.Automation.AutomationLiveSetting.Assertive);
        _saveError.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        _saveError.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Danger");

        _example.SetResourceReference(StyleProperty, "FlyoutButton");
        _example.ToolTip = "查看固定例句，不联网";
        _example.Click += (_, _) => Navigate(Page.Example);

        _back.Click += (_, _) => Navigate(Page.Practice);
        _next.Click += (_, _) => ApplyPage();
        _next.SetResourceReference(Control.BackgroundProperty, "Brush.AccentFill");
        _next.SetResourceReference(Control.ForegroundProperty, "Brush.TextOnAccent");
        _next.BorderThickness = new Thickness(0);

        var footer = new DockPanel { Margin = new Thickness(24, 12, 24, 18), LastChildFill = true };

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(_example);
        var stepHost = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0) };
        stepHost.Children.Add(_stepLabel);
        left.Children.Add(stepHost);
        DockPanel.SetDock(left, Dock.Left);
        footer.Children.Add(left);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _back.Margin = new Thickness(0, 0, 8, 0);
        buttons.Children.Add(_back);
        buttons.Children.Add(_next);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);

        var footerRows = new StackPanel();
        footerRows.Children.Add(footer);
        footerRows.Children.Add(_saveError);
        DockPanel.SetDock(footerRows, Dock.Bottom);

        var root = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        root.Children.Add(footerRows);
        root.Children.Add(_body);
        Content = root;
    }

    private void FollowSettings(AppSettings latest)
    {
        _practice.ShowShortcut(_store);
        if (_page == Page.Hotkeys) FollowHotkeys(latest);
        if (_page == Page.Example) _destination.Text = OnboardingPractice.TranslationNotice(latest);
    }

    private void Navigate(Page page)
    {
        if (!_firstRun && page is not (Page.Practice or Page.Example)) return;
        foreach (var recorder in _recorders.Where(r => r.IsListening)) recorder.SetValue(recorder.Value);
        _recorders.Clear();
        _excludedApps.Clear();
        if (_page == Page.Service)
        {
            _keyBox?.Clear();
            _keyBox = null;
            _freeCard = _ownCard = null;
        }
        _page = page;
        _baseline = _store.Current;
        _summonBaseline = OnboardingHotkeys.From(_baseline);
        _saveError.Visibility = Visibility.Collapsed;
        _stepLabel.Text = page switch
        {
            Page.Privacy => "记录与隐私",
            Page.Hotkeys => "快捷键",
            Page.Service => "配置翻译",
            _ => "",
        };
        _back.Visibility = page == Page.Practice ? Visibility.Collapsed : Visibility.Visible;
        _example.Visibility = page == Page.Practice ? Visibility.Visible : Visibility.Collapsed;
        _next.Content = page is Page.Practice or Page.Example ? (_firstRun ? "开始使用" : "关闭教学") : "保存并返回";
        _body.Content = page switch
        {
            Page.Privacy => PrivacyStep(),
            Page.Hotkeys => SummonStep(),
            Page.Service => TranslateStep(),
            Page.Example => TranslationExample(),
            _ => _practice,
        };
        FollowSettings(_baseline);
        _body.ScrollToTop();
        if (IsLoaded)
        {
            if (page == Page.Practice) _practice.Query.Focus();
            else _back.Focus();
        }
    }

    private void ApplyPage()
    {
        if (_page is Page.Practice or Page.Example)
        {
            Finish();
            return;
        }
        if (!_firstRun) return;
        var saved = _page switch
        {
            Page.Privacy => CommitPrivacy(),
            Page.Hotkeys => CommitSummon(),
            Page.Service => CommitTranslate(),
            _ => false,
        };
        if (saved)
        {
            if (_page == Page.Service) _savedLanguage = true;
            Navigate(Page.Practice);
            _stepLabel.Text = "已保存";
        }
    }

    private void Finish()
    {
        _finished = true;
        MarkCompleted();
        Close();
    }

    /// <summary>记 OnboardingCompleted；关窗路径（X）也会走到。失败要说人话，不许安静。只试一次。</summary>
    private void MarkCompleted()
    {
        if (!_firstRun || _completedMarked || _store.Current.OnboardingCompleted)
        {
            return;
        }

        _completedMarked = true;
        try
        {
            _store.Update(s => s with { OnboardingCompleted = true }, AppPaths.SettingsFile);
        }
        catch (SettingsSaveException failure)
        {
            // 引导的结果没能落盘必须明说（票 23 留尾：MessageBox 换共享
            // ContentDialog）——安静关窗会让人以为一切都好了。
            if (_finished)
            {
                ContentDialog.Show(
                    this,
                    "引导没有保存成功",
                    failure.Message + " 本次可以继续使用，下次启动可能再次显示引导。",
                    new ContentDialogButton("知道了", ContentDialogButtonStyle.Accent, IsCancelFocus: true));
            }
            else
            {
                _shell?.TellUser(failure.Message + " 下次启动可能再次显示引导。");
            }
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        // 录制器在听时，Esc 是它的取消，不是跳过。
        if (e.Handled || e.Key == Key.ImeProcessed || _practice.Composing
            || _recorders.Any(recorder => recorder.IsListening)
            || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        // Alt 组合键以 System 键到来（菜单访问键语义），取真正的键。
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (e.IsRepeat) return;
            if (_page != Page.Practice) Navigate(Page.Practice);
            else if (_practice.Query.Text.Length > 0) _practice.Query.Clear();
            else Finish();
            return;
        }

        if (key == Key.Left && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            e.Handled = true;
            if (_page != Page.Practice) Navigate(Page.Practice);
        }
    }

    private FrameworkElement TranslationExample()
    {
        var panel = new StackPanel();
        var title = new TextBlock { Text = "翻译 · 离线示例", Margin = new Thickness(0, 0, 0, 12) };
        title.SetResourceReference(TextElement.FontSizeProperty, "Type.Subtitle");
        panel.Children.Add(title);
        panel.Children.Add(StepIntro("本页只展示预先写好的译文，不发送文字，不启用翻译服务。"));
        _destination = StepIntro("");
        panel.Children.Add(_destination);
        var answer = new TextBlock
        {
            Text = "请在周五之前确认会议时间。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        answer.SetResourceReference(TextElement.FontSizeProperty, "Type.ContentCompact");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(answer, System.Windows.Automation.AutomationLiveSetting.Polite);
        var reveal = new Button
        {
            Content = "查看示例译文", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 4, 12, 4),
        };
        reveal.Click += (_, _) =>
        {
            var show = answer.Visibility != Visibility.Visible;
            answer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            reveal.Content = show ? "收起示例译文" : "查看示例译文";
        };
        var demo = new StackPanel();
        demo.Children.Add(reveal);
        demo.Children.Add(answer);
        panel.Children.Add(Card("原文", "Please confirm the meeting time before Friday.", demo));
        panel.Children.Add(StepIntro("日常使用：复制文字，右键拾语托盘图标，选择「翻译剪贴板」。如需更改翻译方式，请前往设置。"));
        return panel;
    }

    // --- step 1: 记录与隐私 ---------------------------------------------------------

    private FrameworkElement PrivacyStep()
    {
        var panel = new StackPanel();
        panel.Children.Add(StepIntro("记录保存在本机。暂停记录或命中排除规则时，不会新增剪贴板历史。"));

        // 只读行：文本 · 始终记录（§5.3——不再把"不记录什么"排在前面）。
        var readOnly = new TextBlock { Text = "默认记录", VerticalAlignment = VerticalAlignment.Center };
        readOnly.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        panel.Children.Add(Row("文本", readOnly));

        _recordImages = SwitchRow(_baseline.RecordImages, "复制图片时是否入库");
        panel.Children.Add(Row("图片", _recordImages));
        _recordFiles = SwitchRow(_baseline.RecordFiles, "复制文件时是否入库");
        panel.Children.Add(Row("文件", _recordFiles));

        panel.Children.Add(SectionGap());
        var exclusion = new TextBlock { Text = "排除" };
        exclusion.SetResourceReference(TextElement.FontSizeProperty, "Type.Body");
        exclusion.FontWeight = FontWeights.SemiBold;
        panel.Children.Add(exclusion);

        // 内置清单收进一枚可展开的 chip（§5.3：不再 11 个灰显复选框全列出）。
        var presets = ExclusionPolicy.Presets.Select(rule => rule.Value).ToList();
        var presetHost = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var fold = new ToggleButton
        {
            Content = $"已内置 {presets.Count} 个常见密码管理器 ▾",
            Padding = new Thickness(10, 4, 10, 4),
            Cursor = Cursors.Hand,
        };
        fold.SetResourceReference(BackgroundProperty, "Brush.Surface");
        fold.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        fold.BorderThickness = new Thickness(1);
        fold.SetResourceReference(Border.CornerRadiusProperty, "Radius.Control");
        presetHost.Children.Add(fold);

        var names = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        foreach (var name in presets)
        {
            names.Children.Add(Chip(name));
        }

        fold.Checked += (_, _) => { names.Visibility = Visibility.Visible; fold.Content = $"已内置 {presets.Count} 个常见密码管理器 ▴"; };
        fold.Unchecked += (_, _) => { names.Visibility = Visibility.Collapsed; fold.Content = $"已内置 {presets.Count} 个常见密码管理器 ▾"; };
        presetHost.Children.Add(names);
        panel.Children.Add(presetHost);

        // 只列检测到的正在运行候选（§5.3）——不猜用户装了什么。
        var candidates = _shell?.IsProbe == true ? [] : RunningCandidates(presets);
        var pickHost = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (candidates.Count == 0)
        {
            var none = new TextBlock { Text = "如有其他应用需要排除，可手动添加。", TextWrapping = TextWrapping.Wrap };
            none.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
            none.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
            pickHost.Children.Add(none);
        }
        else
        {
            var ask = new TextBlock { Text = "检测到正在运行的：" };
            ask.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
            ask.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
            pickHost.Children.Add(ask);

            foreach (var name in candidates)
            {
                var captured = name;
                var box = new CheckBox
                {
                    Content = name,
                    Margin = new Thickness(0, 2, 12, 2),
                    Cursor = Cursors.Hand,
                    ToolTip = "勾选后不再记录来自它的复制",
                };
                box.Checked += (_, _) => _excludedApps.Add(captured);
                box.Unchecked += (_, _) => _excludedApps.Remove(captured);
                pickHost.Children.Add(box);
            }
        }

        // ＋ 添加应用…（§5.3）。
        var add = new Button { Content = "＋ 添加应用…", Padding = new Thickness(10, 3, 10, 3), Cursor = Cursors.Hand };
        add.SetResourceReference(StyleProperty, "FlyoutButton");
        var manual = new TextBox { Width = 180, Visibility = Visibility.Collapsed, Padding = new Thickness(6, 3, 6, 3) };
        System.Windows.Automation.AutomationProperties.SetName(manual, "排除的应用名称");
        manual.SetResourceReference(TextBox.BackgroundProperty, "Brush.SurfaceInput");
        var join = new Button { Content = "加入", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0), Visibility = Visibility.Collapsed, Cursor = Cursors.Hand };
        join.SetResourceReference(StyleProperty, "FlyoutButton");
        add.Click += (_, _) =>
        {
            manual.Visibility = Visibility.Visible;
            join.Visibility = Visibility.Visible;
            add.Visibility = Visibility.Collapsed;
            manual.Focus();
        };
        void Join()
        {
            var name = manual.Text.Trim();
            if (name.Length > 0)
            {
                if (_excludedApps.Add(name)) pickHost.Children.Add(Chip(name));
                manual.Clear();
            }
        }
        join.Click += (_, _) => Join();
        manual.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Join();
                e.Handled = true;
            }
        };

        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        addRow.Children.Add(add);
        addRow.Children.Add(manual);
        addRow.Children.Add(join);
        pickHost.Children.Add(addRow);
        panel.Children.Add(pickHost);

        var footnote = new TextBlock
        {
            Text = "勾选与手填的名字都写进排除规则，随时在 设置 → 记录与隐私 修改。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        };
        footnote.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        footnote.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        panel.Children.Add(footnote);
        return panel;
    }

    private bool CommitPrivacy()
    {
        var images = _recordImages?.IsChecked == true;
        var files = _recordFiles?.IsChecked == true;
        if (images == _baseline.RecordImages && files == _baseline.RecordFiles && _excludedApps.Count == 0) return true;
        return TryUpdate(latest => latest with
        {
            RecordImages = images == _baseline.RecordImages ? latest.RecordImages : images,
            RecordFiles = files == _baseline.RecordFiles ? latest.RecordFiles : files,
            ExclusionRules = MergeExclusions(latest),
        });
    }

    /// <summary>用户挑的名单并进现有规则：已有的不动，新的追加，绝不删别人的。</summary>
    private IReadOnlyList<StoredExclusionRule> MergeExclusions(AppSettings latest)
    {
        var kept = latest.ExclusionRules
            .Where(rule => rule.Kind == ExclusionRuleKind.SourceApp)
            .Select(rule => rule.Value)
            .ToList();
        var merged = latest.ExclusionRules.ToList();
        foreach (var name in _excludedApps.Where(name => !kept.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            merged.Add(new StoredExclusionRule(ExclusionRuleKind.SourceApp, name));
        }

        return merged;
    }

    // --- step 2: 呼出 -----------------------------------------------------------------

    private FrameworkElement SummonStep()
    {
        var panel = new StackPanel();
        panel.Children.Add(StepIntro("两组组合键。快速粘贴在输入光标旁呼出窄条，选一条即贴即走（点窄条上的图钉可让它一直留着）；划词翻译抓当前选中。"));

        // 评审 2026-10-16 F-04：全局键在拾语运行期间归拾语，会盖掉其他应用里的同名快捷键——Windows 不会
        // 报这种冲突。先说清楚，录到常见冲突时再就地点名。
        panel.Children.Add(StepIntro("这些组合键在拾语运行期间归拾语所有，会盖掉其他应用里的同名快捷键；录到常见冲突时会在下面提醒。"));

        // 主卡：快速粘贴 + 也用 Win+V（用户需求 2026-10-10 起窄条唯一的入口，
        // 常驻窄条的键撤掉了）。
        var quickConflict = SettingsWindow.ConflictLine();
        _quickRecorder = NewRecorder(HotkeyAction.QuickBar, _baseline.QuickBarHotkey, quickConflict);
        var quickBody = new StackPanel();
        quickBody.Children.Add(_quickRecorder.Build("快速粘贴"));
        quickBody.Children.Add(quickConflict);
        _winVSwitch = new CheckBox { Content = "也用 Win+V 呼出", Cursor = Cursors.Hand, Margin = new Thickness(0, 8, 0, 0) };
        _winVSwitch.SetResourceReference(FrameworkElement.StyleProperty, "ToggleSwitch");
        _winVSwitch.IsChecked = _baseline.TakeOverWinV;
        var winVHint = new TextBlock
        {
            Text = "代替系统的剪贴板面板；默认关闭，关闭即刻还原。",
            TextWrapping = TextWrapping.Wrap,
        };
        winVHint.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        winVHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        var winVStack = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        winVStack.Children.Add(_winVSwitch);
        winVStack.Children.Add(winVHint);
        quickBody.Children.Add(winVStack);
        panel.Children.Add(Card("快速粘贴", "在输入光标旁呼出窄条，选中即粘贴", quickBody));

        // 次卡：划词翻译。
        var captureConflict = SettingsWindow.ConflictLine();
        _captureRecorder = NewRecorder(HotkeyAction.CaptureSelection, _baseline.CaptureHotkey, captureConflict);
        var captureBody = new StackPanel();
        captureBody.Children.Add(_captureRecorder.Build("划词翻译"));
        captureBody.Children.Add(captureConflict);
        panel.Children.Add(Card("划词翻译", "抓取当前选中的文字并翻译", captureBody));

        return panel;
    }

    /// <summary>
    /// 录制器：即时校验五键互撞（含未在此编辑的翻译剪贴板/管理窗），文案逐条点名；录到常见应用里另有
    /// 用处的组合，<paramref name="conflict"/> 那一行就地说一句（不拦）。
    /// </summary>
    private KeyCapRecorder NewRecorder(HotkeyAction action, string initial, TextBlock conflict)
    {
        SettingsWindow.ShowConflict(conflict, initial);
        var recorder = new KeyCapRecorder(
            this,
            initial,
            value => SettingsWindow.ShowConflict(conflict, value),
            combination =>
            {
                var answer = action == HotkeyAction.QuickBar
                    ? SummonAnswer with { QuickBar = combination }
                    : SummonAnswer with { Capture = combination };
                var candidate = answer.ApplyTo(_store.Current, _summonBaseline);
                var problems = HotkeyPlan.Build(candidate).Problems;
                return problems.Count == 0 ? null : string.Join(" ", problems);
            });
        _recorders.Add(recorder);
        return recorder;
    }

    private OnboardingHotkeys SummonAnswer => new(
        _quickRecorder?.Value, _captureRecorder?.Value, _winVSwitch?.IsChecked == true);

    private void FollowHotkeys(AppSettings latest)
    {
        var baseline = OnboardingHotkeys.From(latest);
        if (baseline != _summonBaseline)
        {
            var merged = SummonAnswer.ApplyTo(latest, _summonBaseline);
            _summonBaseline = baseline;
            ShowSummonAnswer(OnboardingHotkeys.From(merged));
        }
    }

    private void ShowSummonAnswer(OnboardingHotkeys answer)
    {
        _quickRecorder!.SetValue(answer.QuickBar);
        _captureRecorder!.SetValue(answer.Capture);
        _winVSwitch!.IsChecked = answer.TakeOverWinV;
    }

    private bool CommitSummon()
    {
        var answer = SummonAnswer;
        _saveError.Visibility = Visibility.Collapsed;
        if (answer == _summonBaseline)
        {
            return true;
        }

        try
        {
            _store.Update(latest => answer.ApplyTo(latest, _summonBaseline), AppPaths.SettingsFile);
            return true;
        }
        catch (SettingsSaveException failure)
        {
            _summonBaseline = OnboardingHotkeys.From(_store.Current);
            ShowSummonAnswer(_summonBaseline);
            _saveError.Text = failure.Message + " 这一步的改动未保存。";
            _saveError.Visibility = Visibility.Visible;
            return false;
        }
    }

    // --- step 3: 翻译 ----------------------------------------------------------------

    private FrameworkElement TranslateStep()
    {
        var panel = new StackPanel();
        panel.Children.Add(StepIntro("选择实际翻译的服务，点下方保存按钮后生效。测试连接和测速会发起真实请求。"));

        // 译文语言：默认取系统显示语言（§5.3；仅真首启预选，重跑尊重已存值）。
        var initialLanguage = !_savedLanguage && _baseline.TargetLanguage == new AppSettings().TargetLanguage
            && !_baseline.IsTranslationConfigured && LanguageOptions.FromSystemUi() is { } system
            ? system
            : _baseline.TargetLanguage;

        _languageState = new ItemState { Text = initialLanguage };
        var picker = ItemEditors.Choice(
            SettingsSchema.Find("service.target-language")!,
            _baseline with { TargetLanguage = initialLanguage },
            _languageState,
            toDisplay: LanguageOptions.ToDisplay,
            toValue: LanguageOptions.ToValue);

        panel.Children.Add(Card("译文语言", "翻译结果使用的语言", picker));

        // 票 41：免费引擎卡在前，披露行写在卡上；自备密钥卡紧随其后。
        var freeCard = Card(
            "免费引擎",
            "无需账号和密钥，装好就能翻译。被翻译的文本发给微软必应翻译的网页接口，不可用时改发腾讯交互翻译；"
            + "这是网页接口而非正式 API，可能随时变更或限流。",
            new TextBlock());
        panel.Children.Add(freeCard);

        // 两张单选卡：免费引擎、自备密钥（评审 2026-10-16 F-05：原先第三张「公共通道 · 即将推出」
        // 点不动，只会让人多想一次"我的文本发给谁"，不再显示）。
        var ownBody = new StackPanel();

        _presetState = new ItemState();
        var presetRow = new ServicePresetRow(
            _baseline,
            _presetState,
            readForm: () =>
            {
                // 凭据留空 = 沿用已存的——只沿用属于这个地址的那把（票 29）。
                var preset = ProviderPresets.Find(_presetState.Text);
                return new ServiceForm(
                    _baseline,
                    preset?.BaseUrl ?? _baseline.BackendBaseUrl,
                    preset?.DefaultModel ?? _baseline.BackendModel,
                    _keyBox?.Password ?? string.Empty);
            },
            applyPreset: _ => ChooseBackend(TranslationBackendKind.OwnKey));

        ownBody.Children.Add(presetRow.Element);

        var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        _keyBox = new PasswordBox { Width = 240, Padding = new Thickness(6, 3, 6, 3) };
        _keyBox.SetResourceReference(PasswordBox.BackgroundProperty, "Brush.SurfaceInput");
        _keyBox.ToolTip = "已保存的凭据不回显；留空 = 保留已存的那个";
        keyRow.Children.Add(new TextBlock
        {
            Text = "凭据",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        keyRow.Children.Add(_keyBox);
        ownBody.Children.Add(keyRow);

        // 已存的密钥属于别家时，凭据框下方说清楚（票 29）；框里开始填了就不再提示。
        _keyBox.PasswordChanged += (_, _) => presetRow.RefreshKeyHint();
        ownBody.Children.Add(presetRow.KeyHint);
        presetRow.RefreshKeyHint();

        // 预选哪张卡由 WireBackendCards 按 OnboardingBackendChoice 定（票 41），这里不再
        // 写死选中自备密钥。
        var ownCard = Card(
            "自备密钥",
            "更好的质量与 AI 动作需要自备密钥。选中即填好服务地址与模型；「申请密钥」直达服务商，「测试连接」当场验证。",
            ownBody);
        WireBackendCards(freeCard, ownCard);
        panel.Children.Add(ownCard);

        var privacy = new TextBlock
        {
            Text = "实际翻译和 AI 操作会将你指定的内容发给相应服务。翻译示例始终只在本地展示。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        };
        privacy.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        privacy.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        panel.Children.Add(privacy);

        return panel;
    }

    /// <summary>
    /// 翻译屏的两张可选卡接线（票 41）：预选哪张由 <see cref="OnboardingBackendChoice.Preselect"/>
    /// 定（真首启且没配置才预选免费引擎，重跑引导尊重已存的选择）；点哪张卡（卡内任何
    /// 位置，含预设下拉与测试连接）或往凭据框里敲字，就是亲手选了它。
    /// </summary>
    private void WireBackendCards(Border freeCard, Border ownCard)
    {
        _freeCard = freeCard;
        _ownCard = ownCard;

        foreach (var (card, kind, name) in new[]
                 {
                     (freeCard, TranslationBackendKind.Free, "免费引擎"),
                     (ownCard, TranslationBackendKind.OwnKey, "自备密钥"),
                 })
        {
            card.Focusable = true;
            System.Windows.Automation.AutomationProperties.SetName(card, name);
            card.Cursor = Cursors.Hand;
            card.PreviewMouseLeftButtonDown += (_, _) => ChooseBackend(kind);
            card.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Space or Key.Enter && ReferenceEquals(e.OriginalSource, card))
                {
                    ChooseBackend(kind);
                    e.Handled = true;
                }
            };
        }

        _keyBox!.PasswordChanged += (_, _) => ChooseBackend(TranslationBackendKind.OwnKey);

        ChooseBackend(OnboardingBackendChoice.Preselect(_baseline, _firstRun));
    }

    private void ChooseBackend(TranslationBackendKind kind)
    {
        _backendChoice = kind;
        _next.Content = kind == TranslationBackendKind.Free ? "保存免费引擎" : "保存自备密钥设置";

        if (_freeCard is not null && _ownCard is not null)
        {
            MarkSelected(_freeCard, selected: kind == TranslationBackendKind.Free);
            MarkSelected(_ownCard, selected: kind == TranslationBackendKind.OwnKey);
        }
    }

    private bool CommitTranslate()
    {
        // The app can update settings while the guide is open. Do not apply a
        // form to a different provider or silently undo a language change.
        if (!OnboardingBackendChoice.CanApply(_baseline, _store.Current))
        {
            _saveError.Text = "翻译配置已在别处更改。请返回练习后重新打开配置。";
            _saveError.Visibility = Visibility.Visible;
            return false;
        }
        if (_backendChoice == TranslationBackendKind.Free)
        {
            var freeLanguage = _languageState?.Text ?? _baseline.TargetLanguage;
            return TryUpdate(latest => latest with
            {
                TargetLanguage = freeLanguage,
                TranslationBackend = TranslationBackendKind.Free,
            });
        }

        var presetId = _presetState?.Text ?? _baseline.BackendPresetId;
        var preset = ProviderPresets.Find(presetId);
        var typedKey = _keyBox?.Password is { Length: > 0 } key ? key : null;
        var language = _languageState?.Text ?? _baseline.TargetLanguage;

        return TryUpdate(latest =>
        {
            var updated = latest with
            {
                TranslationBackend = TranslationBackendKind.OwnKey,
                BackendPresetId = preset?.Id ?? latest.BackendPresetId,
                BackendBaseUrl = preset?.BaseUrl ?? latest.BackendBaseUrl,
                BackendModel = preset?.DefaultModel ?? latest.BackendModel,
                TargetLanguage = language,
            };

            // 票 29：填了密钥就连同它的来源一起写——来源取这一步刚落下的地址，
            // 不是旧地址。没填就不动已存的那一对：换了服务商，它自然不再被带上。
            return typedKey is null ? updated : updated.WithApiKey(typedKey);
        });
    }

    // --- small builders ---------------------------------------------------------------

    private static TextBlock StepIntro(string text)
    {
        var intro = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        intro.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        intro.SetResourceReference(TextBlock.LineHeightProperty, "Line.CaptionMulti");
        intro.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        return intro;
    }

    private static FrameworkElement SectionGap() => new Border { Height = 14 };

    /// <summary>标签列 + 控件列的一行（沿用引导旧版的栅格：96 + 弹性）。</summary>
    private static FrameworkElement Row(string label, FrameworkElement control)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static CheckBox SwitchRow(bool initial, string hint)
    {
        var box = new CheckBox { IsChecked = initial, Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left };
        box.SetResourceReference(FrameworkElement.StyleProperty, "ToggleSwitch");
        box.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetName(box, hint);
        return box;
    }

    private static Border Chip(string text)
    {
        var chip = new Border
        {
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 6),
            Child = new TextBlock { Text = text },
        };
        chip.SetResourceReference(BackgroundProperty, "Brush.Surface");
        chip.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        chip.BorderThickness = new Thickness(1);
        chip.SetResourceReference(Border.CornerRadiusProperty, "Radius.Control");
        return chip;
    }

    /// <summary>
    /// 一张卡（§5.3 的主卡/子卡/次卡）：Surface 底、1px 边、Radius.Control、
    /// 标题加说明在上。
    /// </summary>
    private static Border Card(string title, string description, FrameworkElement body)
    {
        var heading = new TextBlock { Text = title };
        heading.SetResourceReference(TextElement.FontSizeProperty, "Type.Body");
        heading.FontWeight = FontWeights.SemiBold;
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");

        var caption = new TextBlock
        {
            Text = description,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 8),
        };
        caption.SetResourceReference(TextElement.FontSizeProperty, "Type.Caption");
        caption.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");

        var panel = new StackPanel();
        panel.Children.Add(heading);
        panel.Children.Add(caption);
        panel.Children.Add(body);

        var card = new Border
        {
            Child = panel,
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
        };
        card.SetResourceReference(BackgroundProperty, "Brush.Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        card.BorderThickness = new Thickness(1);
        card.SetResourceReference(Border.CornerRadiusProperty, "Radius.Control");
        return card;
    }

    private static void MarkSelected(Border card, bool selected)
        => card.SetResourceReference(Border.BorderBrushProperty, selected ? "Brush.Accent" : "Brush.Border");

    /// <summary>正在运行的密码管理器候选：内置清单已有的不算（已覆盖），其余按名字认。</summary>
    private static List<string> RunningCandidates(IReadOnlyCollection<string> presetNames)
    {
        var known = presetNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using var candidate = process;
            string name;
            try { name = candidate.ProcessName; }
            catch (InvalidOperationException) { continue; } // A process can exit between enumeration and lookup.
            if (name.Length == 0
                || known.Contains(name)
                || found.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (name.Contains("pass", StringComparison.OrdinalIgnoreCase)
                || name.Contains("vault", StringComparison.OrdinalIgnoreCase)
                || name.Contains("keepass", StringComparison.OrdinalIgnoreCase))
            {
                found.Add(name);
            }
        }

        return found;
    }

    private bool TryUpdate(Func<AppSettings, AppSettings> mutate)
    {
        try
        {
            _store.Update(mutate, AppPaths.SettingsFile);
            return true;
        }
        catch (SettingsSaveException failure)
        {
            _saveError.Text = failure.Message + " 这次改动没有生效，可以重试。";
            _saveError.Visibility = Visibility.Visible;
            return false;
        }
    }
}
