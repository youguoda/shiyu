using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shapes;
using System.Windows.Threading;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>词典义项的一行：序号 + 释义文本（词性组内编号）。</summary>
public sealed record SenseEntry(int Number, string Text);

/// <summary>
/// 词典卡上的星标要用的三件事（评审 2026-10-16 F-09），由翻译模块接到翻译记录上：收进（原文、译文、模板、
/// 那张卡）、按词头移出、按词头问在不在。
/// </summary>
public sealed record PanelVocabulary(
    Func<string, string, string, DictionaryCard, bool> Star,
    Func<string, int> Unstar,
    Func<string, bool> IsStarred);

/// <summary>
/// 词典例句：斜体只给拉丁（U-22——含中文的 TextBlock 的 FontStyle 永远
/// Normal，中文没有斜体传统，仿斜只会发虚）。
/// </summary>
public sealed record SenseExample(string Text)
{
    public FontStyle ItalicStyle => LanguageGuess.FromText(Text).Script == TextScript.Latin
        ? FontStyles.Italic
        : FontStyles.Normal;
}

/// <summary>词典同义词行（一条拼好的整行）。</summary>
public sealed record SenseSynonyms(string Line);

/// <summary>
/// 一个词性组（票 22 / §6.2 单词态）：默认 2 条释义 + 1 例句，其余折叠进
/// 「展开全部释义（N）」。展开后整组重建、列表重挂——词典是阅读辅助，
/// 不值得为它引入通知管道。
/// </summary>
public sealed class SenseGroupView
{
    private const int VisibleDefinitions = 2;
    private const int VisibleExamples = 1;

    private readonly DictionarySense _sense;
    private bool _expanded;

    public SenseGroupView(DictionarySense sense) => _sense = sense;

    public string? PartOfSpeech => _sense.PartOfSpeech;

    public IReadOnlyList<object> Visible { get; private set; } = [];

    public int HiddenCount { get; private set; }

    public string ExpandLabel => $"展开全部释义（{HiddenCount}）";

    public Visibility ExpandVisibility => !_expanded && HiddenCount > 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public void Expand()
    {
        _expanded = true;
    }

    /// <summary>按折叠规则重建可见行。折叠窗口仿样稿：释义 1 · 例句 · 释义 2 · 同义词。</summary>
    public void Rebuild()
    {
        var definitions = _sense.Definitions;
        var examples = _sense.Examples;

        var defCount = _expanded ? definitions.Count : Math.Min(VisibleDefinitions, definitions.Count);
        var exCount = _expanded ? examples.Count : Math.Min(VisibleExamples, examples.Count);
        HiddenCount = (definitions.Count - defCount) + (examples.Count - exCount);

        var visible = new List<object>(definitions.Count + examples.Count + 1);
        for (var i = 0; i < defCount; i++)
        {
            visible.Add(new SenseEntry(i + 1, definitions[i]));

            // 例句跟在第一条释义后面（样稿 panel.png 的读法）；展开时全量。
            if (i == 0)
            {
                for (var j = 0; j < exCount; j++)
                {
                    visible.Add(new SenseExample(examples[j]));
                }
            }
        }

        if (_sense.Synonyms.Count > 0)
        {
            visible.Add(new SenseSynonyms("同义词：" + string.Join("、", _sense.Synonyms)));
        }

        Visible = visible;
    }
}

/// <summary>
/// The translation panel: the original above, the translation growing beneath
/// it as the words arrive.
///
/// 票 22 之后译文槽三态同位（§6.2）：加载骨架（150ms 内首字到达就不出
/// 现）、失败时 InfoBar 就地替代译文位（人话 + 重试 + 折叠的原始异常）、
/// 空时折叠。单词态是另一套层级：词头 + 音标 + 发音钮（读原词，
/// ADR-0012）→ 译文即中文释义 → 1 DIP 分隔 → 不装框的词典。
///
/// Like the badge, it never takes focus. That leaves it unable to receive key
/// presses, so Escape is a global hotkey held only while the panel is on
/// screen — see <see cref="_escape"/>.
/// </summary>
public partial class PanelWindow : Window
{
    /// <summary>骨架延迟（§6.2/U-23）：快后端的面板不该闪一下假骨架。</summary>
    private static readonly TimeSpan SkeletonDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>「已复制」的回落时长（§6.2 footer）。</summary>
    private static readonly TimeSpan CopyResetDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>外壳高度上限（§6.2）：min(560, 工作区高 − 16) 的 560 那半边。</summary>
    private const double MaxShellHeight = 560;

    /// <summary>
    /// 按需取得当前热键注册表。常驻热键的增量切换不影响本窗口的 Esc。
    /// </summary>
    private readonly Func<HotkeyRegistry> _hotkeys;
    private readonly IHistoryClipboard _clipboard;
    private readonly Func<ITranslationBackend> _backend;
    private readonly Func<string, string, TranslationSave>? _saveTranslation;

    /// <summary>自动复制译文时静默保存；保留结果区分新增、已有与排除。</summary>
    private readonly Func<string, string, TranslationSave>? _keepTranslation;

    /// <summary>记一条翻译记录（原文、结果、模板名）；开关与排除名单由接收方把关。</summary>
    private readonly Action<string, string, string>? _logTranslation;

    /// <summary>按选中文本现造词典端口；null 表示这段文本不吃词典卡。</summary>
    private readonly Func<string, IDictionaryApi?>? _dictionary;

    private readonly SpeechSynthesis? _speech;

    /// <summary>翻译此刻是否有一条能走的路；null 表示"不归我管"（测试与旧调用）。</summary>
    private readonly Func<bool>? _backendReady;

    /// <summary>「去配置」深链：打开设置的服务页，面板自身让开。</summary>
    private readonly Action? _openSettings;

    /// <summary>
    /// 「用免费引擎」：把翻译方式写成免费引擎（票 41），写成功返回 true。点击就是
    /// 同意——没有任何静默切换；null 表示"不归我管"（测试与旧调用）。
    /// </summary>
    private readonly Func<bool>? _enableFreeEngine;

    /// <summary>
    /// 面板只在前台允许时临时借用 Esc，其他窗口或输入框接手时释放。
    /// </summary>
    private readonly ScopedHold _escape;
    private bool _escapeEligible;
    private CancellationTokenSource? _inFlight;
    private TranslationSession? _session;
    private bool _stopRequested;
    private bool _saved;
    private bool Stopped => _stopRequested || _session?.State == TranslationState.Cancelled;
    private long _generationStart;

    /// <summary>还在出字、节拍刷新可以碰的那一轮；结算时清空，排着没轮到的刷新就此作废。</summary>
    private TranslationSession? _streaming;

    // --- 钉住与自动收起（用户需求 2026-10-20）：不钉时点别处即收（流式中、
    //     指针悬在面板上时例外）；钉着就不收。可见期间的前台哨。 ----------
    private System.Windows.Threading.DispatcherTimer? _foregroundTick;
    private ForegroundWindow _triggerForeground;
    private bool _pointerOnPanel;

    private string _original = string.Empty;
    private string? _sourceApp;
    internal ExpressionBook? Expressions { get; init; }

    /// <summary>星标（评审 2026-10-16 F-09）：没接上就不露面；接上了，卡到了才露面。</summary>
    private readonly PanelVocabulary? _vocabulary;

    /// <summary>此刻卡上的那一张：星标收的就是它。换词、卡作废时清掉。</summary>
    private DictionaryCard? _card;
    private string _target;
    private string? _source;

    /// <summary>面板持有的最新设置（票 42）：模板的解析、循环与"模板是否生效"都读它。</summary>
    private AppSettings _settings;

    /// <summary>
    /// 面板当下选着的提示词模板（票 42）。只活在进程里，不写设置，
    /// 以免一次临时切换改写默认值，或重置用户刚选好的方向。
    /// 面板是复用的实例，下次弹出时仍是这个模板；启动时取默认模板。
    /// </summary>
    private PromptTemplate _template;

    /// <summary>模板是否生效（<see cref="AppSettings.PromptTemplatesApply"/>）：设置变了才重读，不在流式回调里反复建后端。</summary>
    private bool _templatesApply;

    /// <summary>头部与布局据此取舍，随模板、单词态与设置刷新（<see cref="ApplyTemplateChrome"/>）。</summary>
    private PanelTemplateState _templateState;

    /// <summary>逐句对照显示开关。默认关——整段流式是主路径，对照是阅读辅助。</summary>
    private bool _sentenceMode;

    /// <summary>ApplySentenceMode 正在程序化设 IsChecked 的标记（防 Checked 回环）。</summary>
    private bool _applyingMode;

    /// <summary>
    /// 单词态（票 22）：原文是一个词。翻译类模板下摆词典布局——词头行就位、模式分段隐藏、
    /// footer 不放朗读（<see cref="PanelTemplateState.WordLayout"/>）；改写类模板照句子态摆。
    /// </summary>
    private bool _wordMode;

    /// <summary>显示回调可能重入，回到调用点时只允许原来的那次展示继续。</summary>
    private int _presentation;

    /// <summary>词典属于这个词，不属于某一轮翻译。换向、重试、翻译类模板之间切换都能复用。</summary>
    private DictionaryCardSession? _cardSession;

    private IReadOnlyList<SenseGroupView> _senseGroups = [];

    /// <summary>失败态的人话（§6.2 映射）；原始异常只在展开「详细信息」时上屏。</summary>
    private TranslationUserError? _lastError;

    private bool _errorDetailOpen;
    private DispatcherTimer? _skeletonDelay;
    private DispatcherTimer? _copyReset;

    public PanelWindow(
        Func<HotkeyRegistry> hotkeys,
        IHistoryClipboard clipboard,
        Func<ITranslationBackend> backend,
        AppSettings settings,
        Func<string, string, TranslationSave>? saveTranslation = null,
        Func<string, IDictionaryApi?>? dictionary = null,
        SpeechSynthesis? speech = null,
        Func<bool>? backendReady = null,
        Action? openSettings = null,
        Func<bool>? enableFreeEngine = null,
        Func<string, string, TranslationSave>? keepTranslation = null,
        Action<string, string, string>? logTranslation = null,
        PanelVocabulary? vocabulary = null)
    {
        InitializeComponent();
        AutomationProperties.SetItemStatus(PinButton, "未钉住");
        SentencePairs.PreviewMouseLeftButtonDown += (_, _) => _sentenceRangeLost = false;

        _vocabulary = vocabulary;

        _hotkeys = hotkeys;
        _clipboard = clipboard;
        _backend = backend;
        _saveTranslation = saveTranslation;
        _keepTranslation = keepTranslation;
        _logTranslation = logTranslation;
        _dictionary = dictionary;
        _speech = speech;

        // 朗读中按钮显示「停止」（评审 2026-10-16 F-10）；面板关掉时退订，语音服务比面板活得久。
        if (_speech is not null)
        {
            _speech.SpeakingChanged += OnSpeakingChanged;
            Closed += (_, _) => _speech.SpeakingChanged -= OnSpeakingChanged;
        }
        _backendReady = backendReady;
        _openSettings = openSettings;
        _enableFreeEngine = enableFreeEngine;

        _escape = new ScopedHold(() =>
        {
#if DEBUG
            if (DebugOverrides.IsProbe) return new ProbeEscapeScope();
#endif
            return _hotkeys().TryRegisterScoped(
                new Hotkey(HotkeyModifiers.None, 0x1B, "关闭面板"),
                () => Dispatcher.Invoke(OnGlobalEscape));
        });

        // 模板列表开着时，点面板别处就收起它（列表与 chip 上的按下各归它们自己）。
        Shell.PreviewMouseDown += (_, _) =>
        {
            if (TemplateList.IsVisible && !TemplateList.IsMouseOver && !TemplateButton.IsMouseOver)
            {
                CloseTemplateList();
            }
        };

        // 拖动（用户需求 2026-10-09）：按在面板的文字、留白、头尾栏上就拖。只管这一次——换模板、
        // 重试都在原地，下一段文字才回到光标旁；长高时仍钳进它此刻所在的屏幕。
        Shell.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (DragGrip.IsGrip(e.OriginalSource, Shell, TemplateList))
            {
                e.Handled = true;
                DragGrip.Run(this, e, FinishPanelDrag);
            }
        };

        _target = settings.TargetLanguage;
        _source = settings.SourceLanguage;
        _settings = settings;
        _template = PromptTemplates.ResolveDefault(settings);
        _templatesApply = settings.PromptTemplatesApply;
        _templateState = PanelTemplateState.For(_template, _templatesApply, wordMode: false);
        ApplySentenceMode();

        Backdrop.AttachShell(this, Shell, () => BackdropKind.Acrylic);

        ApplySize(settings);
        CornerResize.Attach(this, ResizeGrip, new Size(MinPanelWidth, MinPanelHeight),
            resizing: (_, height) => FitScrollTo(height),
            committed: (width, height) =>
            {
                _preferredWidth = width;
                _userShellHeight = height;
                FitScrollTo(height);
                SizeWanted?.Invoke(width, height);
            });
    }

    // --- 右下角拖拽改尺寸（用户需求 2026-10-28）-------------------------------------------

    private const double DefaultPanelWidth = 420;
    private const double MinPanelWidth = 360;
    private const double MinPanelHeight = 160;

    /// <summary>用户拖出来的外壳高度上限；null = 没拖过，照旧用 <see cref="MaxShellHeight"/>。</summary>
    private double? _userShellHeight;
    private double _preferredWidth;
    private MonitorLayout? _monitor;

    /// <summary>拖完了：宽、高上限（DIP），由拥有者写进设置。</summary>
    public event Action<double, double>? SizeWanted;

    private void ApplySize(AppSettings settings)
    {
        _preferredWidth = Math.Max(MinPanelWidth, settings.PanelWidth ?? DefaultPanelWidth);
        Width = _monitor?.FitWidth(_preferredWidth) ?? _preferredWidth;
        _userShellHeight = settings.PanelMaxHeight is { } height ? Math.Max(MinPanelHeight, height) : null;
    }

    /// <summary>中间滚动区放到整窗正好 <paramref name="shellHeight"/> 高为止：头尾固定，余下的给它。</summary>
    private void FitScrollTo(double shellHeight)
    {
        var fixedChrome = ActualHeight - ContentScroll.ActualHeight;
        ContentScroll.MaxHeight = Math.Max(60, Math.Floor(shellHeight - fixedChrome));
    }

    /// <summary>
    /// 翻译服务是否已配置。公共通道未上线时不构成可用的路（票 08）——
    /// 热键、划词、复制徽标三条路都汇到这里，未配置的结局只有引导卡。
    /// </summary>
    private bool TranslationReady => _backendReady?.Invoke() != false;

    /// <summary>
    /// 译文语言跟随设置即时换新（O-20）：面板是复用实例，改设置不该等
    /// 重启——下一次翻译就用新语言，正在流式中的那一次按它开始时的语言走完。
    /// </summary>
    public void ApplySettings(AppSettings settings)
    {
        _target = settings.TargetLanguage;
        _source = settings.SourceLanguage;

        // 运行时模板只在默认模板或循环列表真的变了时才被覆盖（票 42）：别处改了无关
        // 的设置，用户在面板里切到的模板原样保留。
        _template = PromptTemplates.Reconcile(_settings, settings, _template);
        _settings = settings;
        _templatesApply = settings.PromptTemplatesApply;
        ApplySize(settings);

        // 整套布局而不只是头部：模板生不生效会改单词的摆法（引导卡上点「用免费引擎」就是
        // 这样——改写模板不再作数，单词回到词典布局，随后补的卡才有地方上屏）。
        var wasWordLayout = _templateState.WordLayout;
        ApplyLayoutMode();
        if (!wasWordLayout && _templateState.WordLayout && IsVisible && _session is not null && !Stopped && TranslationReady)
        {
            _ = RequestCard();
            RenderCurrentCard();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        TransientWindow.MakeNonActivating(new WindowInteropHelper(this).Handle, ZBand.Topmost);
    }

    /// <summary>
    /// Shows the panel beside the cursor and starts translating.
    ///
    /// <paramref name="onDisplayed"/> fires exactly when the panel is on screen
    /// (after placement, before the stream starts) — 划词路径靠它钉住"剪贴板
    /// 还原放在翻译面板显示之后"的次序（票 37 的 Glossy 细节）。
    /// </summary>
    public async Task TranslateAsync(string text, Action? onDisplayed = null, string? sourceApp = null)
    {
        // 不激活的面板显示后，触发翻译的应用本来就仍是前台。
        _triggerForeground = ExternalForeground();
        ReleaseEscape();
        AbandonTranslation();
        CloseTemplateList();
        if (_cardSession is not null && !string.Equals(_original.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            DiscardCardSession();
        }
        _original = text;
        _sourceApp = sourceApp;
        var presentation = ++_presentation;
        _lastError = null;
        CollapseError();

        // 清掉上一轮的显示；同词已有的卡仍然在会话里，译文到达后再显示。
        DictionaryArea.Visibility = Visibility.Collapsed;
        _senseGroups = [];
        CardSenses.ItemsSource = null;
        CardPhonetic.Text = string.Empty;
        CardMeta.Text = string.Empty;
        CardMeta.Visibility = Visibility.Collapsed;
        _card = null;
        WordStarButton.Visibility = Visibility.Collapsed;
        SetupCard.Visibility = Visibility.Collapsed;
        ContentScroll.Visibility = Visibility.Visible;
        // 单词态本地可判（与词典端口同一个纯词形规则），头部立刻进入单词
        // 层级，不等词典卡到岸。
        _wordMode = _dictionary is not null
            && (DictionaryWord.IsEnglishWord(text) || DictionaryWord.IsChineseWord(text));
        CardWord.Text = text.Trim();

        OriginalText.Text = text;
        OriginalText.ToolTip = text;
        TranslatedText.Clear();
        TranslatedText.Visibility = Visibility.Collapsed;
        SentencePairs.ItemsSource = null;
        UpdateDirectionLabel();
        ApplyLayoutMode();

        if (!IsVisible)
        {
            Show();
            Application.Current.Activated += OnInputClaimed;
            InputManager.Current.EnterMenuMode += OnInputClaimed;
        }

        // 面板可见期间的前台哨（用户需求 2026-10-20：不钉时点别处即收）。
        _foregroundTick ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _foregroundTick.Tick -= OnForegroundTick;
        _foregroundTick.Tick += OnForegroundTick;
        _foregroundTick.Start();

        // Full opacity immediately, no fade-in: a layered window fading in
        // from transparency never composites (ticket 04's badge finding), so
        // the panel would rely on the translation stream's layout churn to
        // rescue it — arriving late or, with a fast backend, not at all.
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        UpdateLayout();
        MoveBeside(ScreenGeometry.CursorPosition());

        // 面板已显示：此刻之后的剪贴板写不再挡在用户和首帧之间。
        onDisplayed?.Invoke();
        if (!IsVisible || presentation != _presentation) return;

        RefreshEscape(ExternalForeground());
        UpdateFooterState();

        await RunTranslation();
    }

    /// <summary>引导卡：告诉用户去哪，而不是报一个错。</summary>
    private void ShowSetupCard()
    {
        TranslatedText.Clear();
        TranslatedText.Visibility = Visibility.Collapsed;
        SentencePairs.ItemsSource = null;
        ContentScroll.Visibility = Visibility.Collapsed;
        HideSkeleton();
        SetupCard.Visibility = Visibility.Visible;
        UpdateFooterState();
    }

    private void OnOpenSetup(object sender, RoutedEventArgs e)
    {
        _openSettings?.Invoke();

        // 设置窗要落到焦点上，无激活的面板留在原地只会挡视线。
        Dismiss();
    }

    /// <summary>
    /// 引导卡上的「用免费引擎」（票 41）：把翻译方式写成免费引擎，然后就地重译这段文本。
    /// 点击就是同意——文本发往哪里已在这张卡上写明，没有任何静默切换；写设置失败时
    /// 托盘已经说了人话、翻译方式没变，卡就留着。
    /// </summary>
    private async void OnUseFreeEngine(object sender, RoutedEventArgs e)
    {
        // async void 逃出去的异常是进程级崩溃（O-05）：与重试、换向同一条纪律。
        try
        {
            if (_enableFreeEngine?.Invoke() != true)
            {
                return;
            }

            SetupCard.Visibility = Visibility.Collapsed;
            ContentScroll.Visibility = Visibility.Visible;

            await RunTranslation();
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationFailed, failure, ("freeEngine", 1));
            ShowError(TranslationUserErrorMapper.Describe(failure, failure.Message));
        }
    }

    // 只撤销归属。令牌源由创建它的那一轮在后台读取结束后释放，避免迟到回调碰到已释放的源。
    private void AbandonTranslation()
    {
        CancelSentenceRefresh();
        var previous = _inFlight;
        _inFlight = null;
        _session = _streaming = null;
        _stopRequested = false;
        HideSkeleton();
        previous?.Cancel();
    }

    private async Task RunTranslation()
    {
        if (_session is not null) AbandonTranslation();
        // 换向、重试、切模板和新原文都属于新的结果，不能继承旧错误或保存状态。
        _lastError = null;
        CollapseError();
        ResetCopyLabel();
        ResetSaveLabel();
        // 换方向与重试也会走到这里：未配置的结局同样是引导卡，不是异常文本。
        if (!TranslationReady)
        {
            DiscardCardSession();
            ShowSetupCard();
            return;
        }

        // 先让译文进入流式态，再并行取卡。快卡等译文落定，慢卡和例句由 Updated 各自补上。
        var translation = TranslateText();
        var card = RequestCard();
        await translation;
        RenderCurrentCard();
        await card;
    }

    private async Task TranslateText()
    {
        var session = new TranslationSession(_backend());
        // 提示词模板（票 42）：模板不生效（免费引擎）时一律按标准构建，这样免费引擎下
        // 回声换向照常工作。单词态也照当前模板走（用户需求 2026-10-13）。
        var template = PanelTemplateState.For(_template, _templatesApply, _wordMode).Template;
        var request = new TranslationRequest(_original, _target) { SourceLanguage = _source, Template = template };
        uint? copySequence = template.Kind == PromptTemplateKind.Translate && _settings.AutoCopyTranslation
            ? _clipboard.SequenceNumber() : null;
        using var cancellation = _inFlight = new CancellationTokenSource();
        var token = cancellation.Token;
        _session = _streaming = session;
        try
        {
            _generationStart = Environment.TickCount64;
            ClearOutputSelection();
            TranslatedText.Visibility = Visibility.Collapsed;
            SentencePairs.ItemsSource = null;
            UpdateFooterState();
            UpdateHint();
            ArmSkeletonDelay();

            // 整条流在后台线程上读，UI 只按节拍刷新，避免成串到达的片抢占输入。
            var cadence = new RenderCadence(RenderCadence.Default);
            var clock = Stopwatch.StartNew();
            session.Updated += () => StreamRefresh.Request(Dispatcher, cadence, clock, () => RenderStream(session));
            await Task.Run(() => session.RunAsync(request, token));
        }
        finally
        {
            // 回到 UI 线程后只结清自己，不能清掉新一轮的停止按钮或骨架。
            if (ReferenceEquals(_inFlight, cancellation))
            {
                _inFlight = null;
                _streaming = null;
                HideSkeleton();
            }
        }

        if (!ReferenceEquals(_session, session)) return;

        // 部分译文也保留。用户点击停止时，后台可能刚好已结束、还没回到 UI 线程。
        UpdateDirectionLabel(session.CurrentRequest);
        RenderTranslation(session);
        if (SentenceView) RenderSentencePairs(session.Text);
        if (!Stopped && session.State == TranslationState.Failed)
        {
            ShowError(TranslationUserErrorMapper.Describe(session.Failure, session.Error));
        }

        UpdateFooterState();
        UpdateHint();
        if (token.IsCancellationRequested || session.State != TranslationState.Finished || session.Text.Trim().Length == 0)
        {
            return;
        }

        // 自动复制只管翻译，记录也收改写；两者都不接取消或过期的结果。
        if (copySequence is { } expected && _settings.AutoCopyTranslation)
        {
            CopyTranslation(expectedSequence: expected);
            if (_keepTranslation is not null) ShowSaveResult(_keepTranslation(_original, session.Text));
        }

        if (ReferenceEquals(_session, session))
        {
            _logTranslation?.Invoke(request.Text, session.Text, template.Name);
        }
    }

    private Task RequestCard()
    {
        if (!_templateState.WordLayout || _dictionary is null || !IsVisible) return Task.CompletedTask;
        if (_cardSession is null)
        {
            _cardSession = new DictionaryCardSession(_original, _dictionary);
            _cardSession.Updated += RenderCurrentCard;
        }

        return _cardSession.RequestAsync();
    }

    private void DiscardCardSession()
    {
        if (_cardSession is not { } old) return;
        _cardSession = null;
        old.Updated -= RenderCurrentCard;
        old.Cancel();
    }

    /// <summary>在界面线程只读当前会话。译文失败也补卡；流式中、停止、改写或已关窗则不上屏。</summary>
    private void RenderCurrentCard()
    {
        if (!IsVisible || !_templateState.WordLayout || _session is null || _streaming is not null || Stopped
            || _cardSession?.Card is not { } card || ReferenceEquals(_card, card))
        {
            return;
        }

        try
        {
            RenderCard(card);
        }
        catch (Exception)
        {
            // expected: 应用关停时一张迟到的卡不能影响翻译。
        }
    }

    private void RenderCard(DictionaryCard card)
    {
        CardPhonetic.Text = card.Phonetic ?? string.Empty;

        // 本地词典（评审 2026-10-16 F-08）：查的是变形就说一声是谁的变形，再列考试标签。
        var meta = new List<string>();
        if (card.InflectionOf is { Length: > 0 })
        {
            meta.Add($"{card.Word} 的变形");
        }

        meta.AddRange(card.Tags);
        CardMeta.Text = string.Join(" · ", meta);
        CardMeta.Visibility = meta.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _card = card;
        WordStarButton.Visibility = _vocabulary is null ? Visibility.Collapsed : Visibility.Visible;
        ShowStar(_vocabulary?.IsStarred(card.Word) == true);
        _senseGroups = card.Senses.Select(sense =>
        {
            var group = new SenseGroupView(sense);
            group.Rebuild();
            return group;
        }).ToList();
        CardSenses.ItemsSource = _senseGroups;

        DictionaryArea.Visibility = _templateState.WordLayout ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
    }

    private void OnExpandSense(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is SenseGroupView group)
        {
            group.Expand();
            group.Rebuild();

            // 整表重挂是最省事的通知方式：词典行数两位数，重建不可感知。
            CardSenses.ItemsSource = null;
            CardSenses.ItemsSource = _senseGroups;
        }
    }

    // === 译文槽三态（§6.2） ==================================================

    /// <summary>150ms 后仍在干等且一个字都没到，骨架才出现。</summary>
    private void ArmSkeletonDelay()
    {
        HideSkeleton();
        var delay = _skeletonDelay = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = SkeletonDelay,
        };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (_skeletonDelay != delay) return;
            if (_session is { State: TranslationState.Streaming }
                && _session.Text.Length == 0
                && TranslatedText.Visibility == Visibility.Collapsed
                && SetupCard.Visibility == Visibility.Collapsed)
            {
                LoadingSkeleton.Visibility = Visibility.Visible;
                UpdateHint();
            }
        };
        delay.Start();
    }

    private void HideSkeleton()
    {
        _skeletonDelay?.Stop();
        _skeletonDelay = null;
        LoadingSkeleton.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 译文渲染：按 Markdown 排（用户需求 2026-10-10，ADR-0014），流式尾随静态 accent 光标块
    /// （与字同高，不闪烁）。复制、存入历史、自动复制拿的仍是 session.Text 原文。
    /// </summary>
    private void RenderTranslation(TranslationSession session)
    {
        var text = session.Text;
        if (text.Length == 0)
        {
            // 空态：折叠，不白占一行（§6.2）。
            TranslatedText.Visibility = Visibility.Collapsed;
            return;
        }

        if (SentenceView)
        {
            TranslatedText.Visibility = Visibility.Collapsed;
            return;
        }

        TranslatedText.Visibility = Visibility.Visible;
        TranslatedText.Show(text, streaming: session.State == TranslationState.Streaming);
    }

    /// <summary>失败态：人话标题 + 说明 + 重试/服务设置；原始异常折叠。</summary>
    private void ShowError(TranslationUserError error)
    {
        _lastError = error;
        ErrorBar.Title = error.Title;
        ErrorBar.Message = error.Detail;
        ErrorBar.IsOpen = true;
        ErrorBar.Visibility = Visibility.Visible;

        ErrorActions.Visibility = Visibility.Visible;
        RetryButton.Visibility = error.ShowRetry ? Visibility.Visible : Visibility.Collapsed;
        ErrorSettingsButton.Visibility = error.ShowSettings ? Visibility.Visible : Visibility.Collapsed;
        CollapseErrorDetail();
    }

    private void CollapseError()
    {
        ErrorBar.Visibility = Visibility.Collapsed;
        ErrorActions.Visibility = Visibility.Collapsed;
        CollapseErrorDetail();
    }

    /// <summary>折叠「详细信息」——原始异常只在展开那一刻才进 UIA 树。</summary>
    private void CollapseErrorDetail()
    {
        _errorDetailOpen = false;
        ErrorDetailText.Text = string.Empty;
        ErrorDetailText.Visibility = Visibility.Collapsed;
        ErrorDetailChevron.Text = "\uE70D";
        ErrorDetailToggle.ToolTip = "展开原始错误信息";
    }

    private void OnToggleErrorDetail(object sender, RoutedEventArgs e)
    {
        _errorDetailOpen = !_errorDetailOpen;
        if (_errorDetailOpen)
        {
            ErrorDetailText.Text = _lastError?.Raw ?? string.Empty;
            ErrorDetailText.Visibility = Visibility.Visible;
            ErrorDetailChevron.Text = "\uE70E";
            ErrorDetailToggle.ToolTip = "收起原始错误信息";
        }
        else
        {
            CollapseErrorDetail();
        }
    }

    private void OnCopyErrorDetail(object sender, RoutedEventArgs e)
    {
        if (_lastError is null)
        {
            return;
        }

        _clipboard.SetText(_lastError.Raw);
    }

    private async void OnRetry(object sender, RoutedEventArgs e)
    {
        // async void 逃出去的异常是进程级崩溃（O-05）：与换向同一条纪律。
        try
        {
            await RunTranslation();
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationFailed, failure, ("retry", 1));
            ShowError(TranslationUserErrorMapper.Describe(failure, failure.Message));
        }
    }

    private void OnOpenErrorSettings(object sender, RoutedEventArgs e)
    {
        _openSettings?.Invoke();
        Dismiss();
    }

    // === 布局模式：句子 / 逐句 / 单词 ========================================

    /// <summary>头部与原文块随模式换脸：逐句与单词都藏顶部原文。</summary>
    private void ApplyLayoutMode()
    {
        // 模式分段与方向标签一并随模板取舍（票 42）：单词态没有分段，改写类固定整段。
        ApplyTemplateChrome();

        // 词典布局跟着模板走（用户需求 2026-10-13：单词也能换模板）：改写类收起词头与卡，
        // 切回翻译类，已经到了的卡原样回来。
        var wordLayout = _templateState.WordLayout;
        if (!wordLayout) _cardSession?.Cancel();
        WordHeader.Visibility = wordLayout ? Visibility.Visible : Visibility.Collapsed;
        DictionaryArea.Visibility = wordLayout && CardSenses.ItemsSource is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplySentenceMode();
    }

    /// <summary>
    /// 实际生效的逐句对照（票 42；评审 appa04-F003）：改写类模板与单词态的词典布局下
    /// 固定为整段——改写结果和原文的句子对不上，单词也不是句子。用户原来的选择仍留在
    /// <see cref="_sentenceMode"/> 里，回到翻译类模板的句子时恢复，模式分段也随之可用。
    /// </summary>
    private bool SentenceView
        => PanelOutputPolicy.ShowsSentencePairs(
            _sentenceMode, _templateState.WordLayout, _templateState.Template.Kind);

    /// <summary>
    /// 头部按模板换脸（票 42）：模板含 {target} 时读作"中文 ⇄ 英语 · 口语"，不含时隐藏
    /// 源语言、⇄ 与目标语言，只显示模板名；模板不生效（免费引擎）时按钮隐藏。
    /// 取舍全在 <see cref="PanelTemplateState"/>（Core，有测试），这里只照着显示。
    /// </summary>
    private void ApplyTemplateChrome()
    {
        var state = _templateState = PanelTemplateState.For(_template, _templatesApply, _wordMode);

        TemplateButton.Visibility = state.ButtonVisible ? Visibility.Visible : Visibility.Collapsed;
        TemplateName.Text = _template.Name;
        if (!state.ButtonVisible)
        {
            // 模板不生效时 chip 退场：它打开的列表不能比它活得久。
            CloseTemplateList();
        }

        // 按钮上的名字按显示宽度截断；tooltip 与无障碍名用全名，随状态更新
        // （探针的 a11y 全件具名扫描要求零无名件）。
        TemplateButton.ToolTip = $"{_template.Name} · 点击选择提示词模板";
        AutomationProperties.SetName(TemplateButton, state.AccessibleName);

        var direction = state.DirectionVisible ? Visibility.Visible : Visibility.Collapsed;
        SourceLabel.Visibility = direction;
        SwapButton.Visibility = direction;
        TargetLabel.Visibility = direction;
        TemplateSeparator.Visibility = direction;

        ModeSegment.Visibility = state.ModeSegmentVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 点 chip：开合模板列表（用户需求 2026-10-09：与反向输入框一样挑，原来是点一下循环到
    /// 下一个）。列表是全部模板，包括不在 Ctrl+E 循环里的那些，当前的打勾。
    /// </summary>
    private void OnTemplateButtonClick(object sender, RoutedEventArgs e)
    {
        if (TemplateList.IsVisible)
        {
            CloseTemplateList();
            return;
        }

        TemplateList.Content = TemplateMenu.Build(PromptTemplates.All(_settings), _template.Id, PickTemplate);
        TemplateList.Visibility = Visibility.Visible;
        UpdateHint();
    }

    private void CloseTemplateList()
    {
        var wasOpen = TemplateList.IsVisible;
        TemplateList.Visibility = Visibility.Collapsed;
        TemplateList.Content = null;
        if (wasOpen)
        {
            UpdateHint();
        }
    }

    /// <summary>Esc：先收模板列表；钉着先取消钉（面板留下，恢复自动收起）；都没了才关面板（列表是一层，同反向输入框）。</summary>
    private void OnEscape()
    {
        if (TemplateList.IsVisible)
        {
            CloseTemplateList();
            return;
        }

        if (Pinned)
        {
            Unpin();
            return;
        }

        Dismiss();
    }

    private async void PickTemplate(PromptTemplate template)
    {
        CloseTemplateList();
        await SwitchTemplate(template);
    }

    /// <summary>
    /// 换到选中的模板，并立即用它重跑当前原文（票 42）。走换方向那条重跑路径
    /// （<see cref="OnSwapDirection"/> → <see cref="RunTranslation"/>），在途请求照旧取消。
    /// 只改运行时状态，不写设置——理由见 <see cref="_template"/>。
    /// </summary>
    private async Task SwitchTemplate(PromptTemplate next)
    {
        // 从 async void 进来，逃出去的异常是进程级崩溃（O-05）：与换向同一条纪律。
        try
        {
            if (next.Id == _template.Id)
            {
                // 挑的就是当前这个：不白白重跑一遍。
                return;
            }

            _template = next;

            // 改写类固定整段、单词收起词典布局；切回翻译类恢复用户原来的选择与词典布局。
            ApplyLayoutMode();
            await RunTranslation();
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationFailed, failure, ("template", 1));
            ShowError(TranslationUserErrorMapper.Describe(failure, failure.Message));
        }
    }

    private void OnModeWholeSegment(object sender, RoutedEventArgs e)
    {
        if (_applyingMode)
        {
            return;
        }

        _sentenceMode = false;
        ApplySentenceMode();
    }

    private void OnModeSentenceSegment(object sender, RoutedEventArgs e)
    {
        if (_applyingMode)
        {
            return;
        }

        _sentenceMode = true;
        ApplySentenceMode();
    }

    /// <summary>
    /// ToggleButton 被再次点击（或 UIA 切换）时会先把自己取消勾选：只发 Unchecked，
    /// Checked 不再触发。模式没有改变，<see cref="_sentenceMode"/> 仍是用户选的那个；
    /// 按它把勾选原位摆回，保证「整段 / 逐句」任何一次点击后都恰好一个页签亮着。
    /// </summary>
    private void OnModeSegmentUnchecked(object sender, RoutedEventArgs e)
    {
        if (_applyingMode)
        {
            return;
        }

        ApplySentenceMode();
    }

    /// <summary>开关只切显示：对照数据由同一份流式文本现算，切换零成本、随时可翻。
    /// Checked 事件（而非 Click）让键盘与 UIA 也能驱动；程序化设 IsChecked
    /// 由 <see cref="_applyingMode"/> 挡住回环；再次点击已选中的页签只发 Unchecked，
    /// 由 <see cref="OnModeSegmentUnchecked"/> 摆回勾选。</summary>
    private void ApplySentenceMode()
    {
        _applyingMode = true;
        try
        {
            WholeSegment.IsChecked = !_sentenceMode;
            SentenceSegment.IsChecked = _sentenceMode;
            SpeakButton.Visibility = _templateState.WordLayout ? Visibility.Collapsed : Visibility.Visible;

            // 顶部原文块：逐句模式的原文在句对里；词典布局下的"原文"是词头。
            OriginalText.Visibility = SentenceView || _templateState.WordLayout
                ? Visibility.Collapsed
                : Visibility.Visible;

            if (SentenceView)
            {
                TranslatedText.ResetSelection();
                TranslatedText.Visibility = Visibility.Collapsed;
                SentencePairs.Visibility = Visibility.Visible;
                RenderSentencePairs(_session?.Text ?? string.Empty);
            }
            else
            {
                CancelSentenceRefresh();
                SentencePairs.Visibility = Visibility.Collapsed;
                SentencePairs.ItemsSource = null;
                _selectedSentence = null;
                _sentenceRangeLost = false;
                // The hidden Markdown document is deliberately not updated
                // while streaming in paired mode. Rebuild from this session.
                if (_session is { } current) RenderTranslation(current);
                else TranslatedText.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _applyingMode = false;
        }
    }

    private TextBox? _selectedSentence;
    private bool _sentenceRangeLost;

    private void OnSentenceSelection(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box || !box.IsVisible) return;
        if (box.SelectionLength == 0)
        {
            if (ReferenceEquals(box, _selectedSentence)) _selectedSentence = null;
            return;
        }
        var old = _selectedSentence;
        _sentenceRangeLost = false;
        _selectedSentence = box;
        if (old is not null && old != box) old.Select(0, 0);
    }

    private void ClearOutputSelection()
    {
        _selectedSentence = null;
        _sentenceRangeLost = false;
        TranslatedText.ResetSelection();
    }

    private string? SelectedOutput
    {
        get
        {
            if (!SentenceView) return TranslatedText.IsVisible ? TranslatedText.SelectedContent : null;
            if (_sentenceRangeLost) return "";
            return _selectedSentence is { IsVisible: true, SelectionLength: > 0 } box ? box.SelectedText : null;
        }
    }

    // Re-pairing can change most rows at once. Keep the item identity and its
    // TextBox; rebinding the whole container also invalidates its selection.
    private sealed class SentenceRow(SentencePair pair) : INotifyPropertyChanged
    {
        internal SentencePair Pair { get; private set; } = pair;
        public string Original => Pair.Original;
        public string Translated => Pair.Translated;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(SentencePair next)
        {
            var old = Pair;
            Pair = next;
            if (old.Original != next.Original)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Original)));
            if (old.Translated != next.Translated)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Translated)));
        }
    }

    private DispatcherOperation? _pendingPairs;

    private void CancelSentenceRefresh()
    {
        _pendingPairs?.Abort();
        _pendingPairs = null;
    }

    private void RenderSentencePairs(string translated)
    {
        // A newer snapshot supersedes the unrendered tail. Comparing stable
        // row values below makes replaying from index zero inexpensive.
        CancelSentenceRefresh();
        var pairs = SentenceAlign.Pair(_original, translated);
        NoteStreamPhase("align");
        if (SentencePairs.ItemsSource is not ObservableCollection<SentenceRow> rows)
        {
            _selectedSentence = null;
            _sentenceRangeLost = false;
            rows = [];
            SentencePairs.ItemsSource = rows;
        }

        // Yield after a slow TextBox update. Also cap cheap changes: WPF
        // defers template creation and layout until after this callback.
        int index = 0;
        void ApplySlice()
        {
            var continuation = _pendingPairs is not null;
            _pendingPairs = null;
            if (SentencePairs.ItemsSource != rows || !SentenceView || !IsVisible) return;
            var slice = Stopwatch.GetTimestamp();
            var follow = continuation && StreamScroll.ShouldFollow(ContentScroll, SelectedOutput is not null);
            int changes = 0;
            NoteStreamPhase("slice");
            while (rows.Count > pairs.Count || index < pairs.Count)
            {
                if (rows.Count > pairs.Count)
                {
                    if (ReferenceEquals(_selectedSentence?.DataContext, rows[^1]))
                    {
                        _selectedSentence = null;
                        _sentenceRangeLost = true;
                    }
                    rows.RemoveAt(rows.Count - 1);
                }
                else
                {
                    int i = index++;
                    if (i == rows.Count) rows.Add(new SentenceRow(pairs[i]));
                    else if (rows[i].Pair != pairs[i]) UpdateSentenceRow(rows[i], pairs[i]);
                    else continue;
                    NotePairUpdate(i, pairs[i].Translated.Length);
                }
                if (++changes >= 16 || Stopwatch.GetElapsedTime(slice).TotalMilliseconds >= 8) break;
            }
            if (rows.Count > pairs.Count || index < pairs.Count)
                _pendingPairs = Dispatcher.InvokeAsync(ApplySlice, DispatcherPriority.Background);
            if (follow) ContentScroll.ScrollToEnd();
        }
        ApplySlice();
        NoteStreamPhase("rows");
    }

    private void UpdateSentenceRow(SentenceRow row, SentencePair pair)
    {
        // Selection may change while an earlier slice yields. Read it at
        // the point this row changes, never from an earlier dispatcher turn.
        var box = _selectedSentence;
        if (box is null || !ReferenceEquals(box.DataContext, row) || row.Translated == pair.Translated)
        {
            row.Update(pair);
            return;
        }
        var start = box.SelectionStart;
        var text = box.SelectedText;
        _selectedSentence = null;
        _sentenceRangeLost = true;
        box.Select(0, 0);
        row.Update(pair);
        if (_sentenceRangeLost && box.IsVisible && text.Length > 0 && box.Text == pair.Translated
            && start <= box.Text.Length && box.Text.AsSpan(start).StartsWith(text, StringComparison.Ordinal))
            box.Select(start, text.Length);
    }

    partial void NoteStreamPhase(string phase);
    partial void NotePairUpdate(int index, int length);

    /// <summary>
    /// 按节拍刷新一回流式的译文（UI 线程，后台优先级；见 <see cref="StreamRefresh"/>）。读的是此刻
    /// 会话里完整的一份——两回刷新之间到的片一并带上。不强制布局：原来每一片都 UpdateLayout，布局
    /// 交还给 WPF 按渲染优先级做。
    /// </summary>
    private void RenderStream(TranslationSession session)
    {
        if (!ReferenceEquals(_streaming, session))
        {
            return;
        }

        NoteStreamPhase("start");
        // 首字到达（或失败/取消）：骨架再也没必要出现。
        if (session.Text.Length > 0 || session.State != TranslationState.Streaming)
        {
            HideSkeleton();
        }

        // 要不要跟到底，按内容长高之前的位置判断。
        var follow = StreamScroll.ShouldFollow(ContentScroll, SelectedOutput is not null);

        RenderTranslation(session);
        NoteStreamPhase("text");
        if (SentenceView)
        {
            RenderSentencePairs(session.Text);
        }

        // The label follows the request actually on the wire: an echo
        // retry swaps the direction under the user, and the label must
        // not keep claiming the direction that just failed.
        UpdateDirectionLabel(session.CurrentRequest);
        NoteStreamPhase("direction");

        if (follow)
        {
            ContentScroll.ScrollToEnd();
        }

        UpdateFooterState();
        UpdateHint();
        NoteStreamPhase("finish");
    }

    // === footer ==============================================================

    /// <summary>没有译文时禁用复制/朗读/存入（U-24——消除假可用）。</summary>
    private void UpdateFooterState()
    {
        var busy = _streaming is not null;
        var stopped = !busy && Stopped;
        StopGeneration.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StopGeneration.IsEnabled = busy && _inFlight?.IsCancellationRequested == false;
        RestartGeneration.Visibility = stopped ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Visibility = busy || stopped ? Visibility.Collapsed : Visibility.Visible;
        var hasText = _session?.Text.Trim().Length > 0;
        KeepExpression.Visibility = Expressions is not null && hasText && !busy && !stopped
            && _session is { State: TranslationState.Finished, CurrentRequest.Template.Kind: PromptTemplateKind.Translate }
            ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.IsEnabled = hasText;
        EditOutput.IsEnabled = hasText;
        SpeakButton.IsEnabled = hasText && _speech is not null;
        SaveButton.IsEnabled = !busy && !stopped && !_saved && _saveTranslation is not null
            && _session is { State: TranslationState.Finished }
            && hasText;
    }

    private void OnStopGeneration(object sender, RoutedEventArgs e)
    {
        if (_streaming is null || _inFlight is null)
        {
            return;
        }

        _stopRequested = true;
        _cardSession?.Cancel();
        _inFlight.Cancel();
        UpdateFooterState();
        UpdateHint();
    }

    /// <summary>只展示能确认的阶段；还没有正文不代表模型正在推理。</summary>
    private void UpdateHint()
    {
        if (_streaming is { } session)
        {
            var phase = _inFlight?.IsCancellationRequested == true ? "正在停止"
                : session.Text.Length == 0 ? "等待正文" : "正在生成";
            var seconds = (Environment.TickCount64 - _generationStart) / 1000;
            HintText.Text = seconds > 0 ? $"{phase} · {seconds} 秒" : phase;
            return;
        }

        HintText.Text = Stopped ? "已停止" : _escape.IsHeld switch
        {
            false => "点 ✕ 关闭",
            _ when TemplateList.IsVisible => "Esc 收起",
            _ when Pinned => "Esc 取消钉住",
            _ => "Esc 关闭",
        };
    }

    private string SpeechTarget => SelectedOutput ?? MarkdownText.Plain(_session?.Text ?? "");

    private void OnSpeak(object sender, RoutedEventArgs e)
    {
        if (_speech is null) return;
        if (_speech.IsSpeaking)
        {
            _speech.Stop();
            return;
        }
        if (_session is null || SpeechTarget.Trim() is not { Length: > 0 } text) return;

        // 读的是当前屏上的译文，用的语言也随它——回声换向后读的应该是
        // 换向后的那段，方向标签看到的是哪个，耳朵听到的就是哪个。
        var language = _session.CurrentRequest?.TargetLanguage ?? _target;
        _speech.SpeakOrStop(text, SpeechLanguage.CulturePrefix(language));
    }


    /// <summary>
    /// 朗读中按钮显示「停止」（评审 2026-10-16 F-10）：两枚朗读钮（底栏读译文、词头读原词）一起换成停止的样子，
    /// 读完、停下就换回来。事件可能来自语音线程，回界面线程再改。
    /// </summary>
    private void OnSpeakingChanged(bool speaking) => Dispatcher.BeginInvoke(() =>
    {
        var glyph = speaking ? "\uE71A" : "\uE767";
        SpeakGlyph.Text = glyph;
        WordSpeakGlyph.Text = glyph;
        SpeakLabel.Text = speaking ? "停止" : "朗读";
        SpeakButton.ToolTip = speaking ? "停止朗读" : "朗读选中文字，未选中时朗读译文";
        WordSpeakButton.ToolTip = speaking ? "停止朗读" : "朗读这个词";
        System.Windows.Automation.AutomationProperties.SetName(SpeakButton, speaking ? "停止朗读" : "朗读");
        System.Windows.Automation.AutomationProperties.SetName(WordSpeakButton, speaking ? "停止朗读" : "朗读这个词");
    });

    /// <summary>
    /// 词典卡上的星标（评审 2026-10-16 F-09）：空心点下去收进生词本，实心点下去移出。收的是此刻卡上的那一张，
    /// 连同这次查词的原文、译文与模板；翻译记录关着也收得进（那是用户自己点的）。
    /// </summary>
    private void OnStarWord(object sender, RoutedEventArgs e)
    {
        if (_card is not { } card || _vocabulary is not { } vocabulary)
        {
            return;
        }

        try
        {
            if (vocabulary.IsStarred(card.Word))
            {
                vocabulary.Unstar(card.Word);
                ShowStar(false);
                return;
            }

            ShowStar(vocabulary.Star(_original, _session?.Text ?? string.Empty, _templateState.Template.Name, card));
        }
        catch (Exception failure)
        {
            // 库被占着一类的意外：星标保持原样，留一行日志。
            Log.Event(LogEvent.TranslationLogFailed, failure, ("vocabulary", 1));
        }
    }

    private void ShowStar(bool starred)
    {
        WordStarGlyph.Text = starred ? "\uE735" : "\uE734";
        WordStarButton.ToolTip = starred ? "已在生词本里 · 再点移出" : "收进生词本";
        System.Windows.Automation.AutomationProperties.SetName(WordStarButton, starred ? "移出生词本" : "收进生词本");
    }

    /// <summary>
    /// 词头旁的发音钮读的是**原词**（ADR-0012 拍板）：查词的人想听的是
    /// 发音，不是译文的朗读。音色跟源语言——正是单词态 footer 不再放
    /// 朗读按钮换来的那一枚。
    /// </summary>
    private void OnSpeakWord(object sender, RoutedEventArgs e)
    {
        if (_speech is null || _original.Trim() is not { Length: > 0 } word)
        {
            return;
        }

        var language = _session?.CurrentRequest?.SourceLanguage
            ?? _source
            ?? LanguageGuess.FromText(word).LanguageName;
        _speech.SpeakOrStop(word, SpeechLanguage.CulturePrefix(language));
    }

    /// <summary>
    /// Hands the finished pair to whoever owns history. The link to the
    /// original entry is resolved there — here there is only text.
    /// </summary>
    private void OnSaveToHistory(object sender, RoutedEventArgs e)
    {
        if (!IsVisible || _saved || Stopped || _streaming is not null || _saveTranslation is null
            || _session is not { State: TranslationState.Finished } session
            || session.Text.Trim() is not { Length: > 0 } translated)
        {
            return;
        }

        ShowSaveResult(_saveTranslation(_original, translated));
    }

    private void OnKeepExpression(object sender, RoutedEventArgs e)
    {
        if (Expressions is null || !KeepExpression.IsVisible || !KeepExpression.IsEnabled || Stopped || _streaming is not null
            || _session is not { State: TranslationState.Finished, CurrentRequest.Template.Kind: PromptTemplateKind.Translate } session)
            return;
        var result = ExpressionUi.Save(Expressions, _original, session.Text, _sourceApp, KeepExpression, HintText);
        if (result is ExpressionSave.Saved or ExpressionSave.Existing)
        {
            ExpressionGlyph.Text = "\uE735";
            ExpressionLabel.Text = "已保存";
            ShowSaveResult(result == ExpressionSave.Saved ? TranslationSave.Saved : TranslationSave.AlreadyPresent);
        }
    }

    private void ShowSaveResult(TranslationSave result)
    {
        _saved = result is TranslationSave.Saved or TranslationSave.AlreadyPresent;
        SaveButton.IsEnabled = !_saved && _saveTranslation is not null;
        SaveLabel.Text = result switch
        {
            TranslationSave.Saved => "已存入",
            TranslationSave.AlreadyPresent => "已存在",
            TranslationSave.Excluded => "已排除",
            _ => "未存入",
        };
        // 票 27：轻反馈让屏幕阅读器也听见（Polite——不打断）。
        AutomationProperties.SetName(SaveButton, SaveLabel.Text);
        AutomationProperties.SetLiveSetting(SaveButton, AutomationLiveSetting.Polite);
    }

    /// <summary>
    /// 按住 Shift 点「复制」，复制的是框里看到的纯文字（评审 2026-10-16 F-02：贴进微信这类不认
    /// Markdown 的地方，`**`、`#` 原样留在那里）。不按 Shift 仍是模型给的原文——贴进 Markdown 文档的
    /// 人要的是它。
    /// </summary>
    private void OnCopy(object sender, RoutedEventArgs e)
        => CopyTranslation(plain: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), useSelection: true);

    private void OnEditOutput(object sender, RoutedEventArgs e)
    {
        if (_session is not { Text.Length: > 0 } session) return;
        var text = SelectedOutput ?? session.Text;
        if (text.Length == 0)
        {
            HintText.Text = "译文已更新，请重新选择文字";
            return;
        }
        ReleaseEscape();
        UpdateHint();
        App.EditResult(text, _sourceApp);
    }

    /// <summary>复制当前译文并让复制钮说一会儿真话：手动点与自动复制译文共用。</summary>
    private void CopyTranslation(bool plain = false, bool useSelection = false, uint? expectedSequence = null)
    {
        if (_session is null || _session.Text.Length == 0)
        {
            return;
        }

        // 自动复制始终取完整结果，不能因为用户正在拖选就丢掉其余正文。
        var text = useSelection && SelectedOutput is { } selected
            ? selected
            : plain ? MarkdownText.PasteText(_session.Text) : _session.Text;
        if (useSelection && text.Length == 0)
        {
            HintText.Text = "译文已更新，请重新选择文字";
            return;
        }
        var copied = text.Length > 0 && _clipboard.SetText(text, expectedSequence);
        var keptNewer = !copied && expectedSequence.HasValue && _clipboard.SequenceNumber() != expectedSequence;
        CopyLabel.Text = copied ? (plain ? "已复制纯文本" : "已复制") : keptNewer ? "未覆盖" : "复制失败";

        // 票 27 / U-29：状态变化同步给屏幕阅读器——名字跟着按钮走（内容是
        // 面板，UIA 派生不出名字），轻反馈 Polite、失败 Assertive。
        AutomationProperties.SetName(CopyButton, keptNewer ? "已保留新复制的内容，未自动复制译文" : CopyLabel.Text);
        AutomationProperties.SetLiveSetting(
            CopyButton,
            copied ? AutomationLiveSetting.Polite : AutomationLiveSetting.Assertive);

        // 「已复制」1.5 秒后回落（§6.2）：按钮说真话，但只说一会儿。
        _copyReset?.Stop();
        var reset = _copyReset = new DispatcherTimer { Interval = CopyResetDelay };
        reset.Tick += (_, _) =>
        {
            reset.Stop();
            if (_copyReset == reset) ResetCopyLabel();
        };
        reset.Start();
    }

    private void ResetCopyLabel()
    {
        _copyReset?.Stop();
        _copyReset = null;
        CopyLabel.Text = "复制";
        AutomationProperties.SetName(CopyButton, "复制");
    }

    /// <summary>
    /// 换模板重跑出来的是另一份结果：此前存过的"已存入"不该留在能再存的按钮上
    /// （票 42）。名字与文字一起回落，屏幕阅读器听到的和眼睛看到的一致。
    /// </summary>
    private void ResetSaveLabel()
    {
        _saved = false;
        KeepExpression.IsEnabled = true;
        ExpressionGlyph.Text = "\uE734";
        ExpressionLabel.Text = "收藏表达";
        AutomationProperties.SetName(KeepExpression, "收藏表达");
        SaveLabel.Text = "存入历史";
        AutomationProperties.SetName(SaveButton, "存入历史");
    }

    // === 定位与夹回 ==========================================================

    private void MoveBeside(ScreenPoint cursor)
    {
        var monitor = ScreenGeometry.LayoutAt(cursor);
        FitToMonitor(monitor);
        var placed = BadgePlacement.Place(
            cursor,
            monitor.PixelsX(ActualWidth),
            monitor.PixelsY(ActualHeight),
            monitor.Work);

        // A global surface: the translation panel belongs to the copy, not to
        // the bar, and keeps the topmost band wherever the bar sits.
        TransientWindow.MoveTo(new WindowInteropHelper(this).Handle, placed, ZBand.Topmost);
        ClampIntoWorkArea();
    }

    private void FinishPanelDrag(bool moved)
    {
        if (!moved || !IsVisible || !WindowRects.TryGet(new WindowInteropHelper(this).Handle, out var rect)) return;
        FitToMonitor(ScreenGeometry.LayoutAround(rect));
        ClampIntoWorkArea();
    }

    private void FitToMonitor(MonitorLayout monitor)
    {
        _monitor = monitor;
        Width = monitor.FitWidth(_preferredWidth);
        CapScrollToWorkArea(monitor);
        UpdateLayout();
    }

    /// <summary>
    /// 每次尺寸变化都重新夹回工作区（§6.2/U-23）：词典卡晚到、译文长出
    /// 滚动区时，面板不再越出屏幕底部——先把中间滚动区收矮到外壳上限
    /// 之内，再把整个窗口拉回工作区。
    /// </summary>
    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }

        // 窄窗保留生成阶段和「编辑 / 解释」文字，朗读和存入改用带提示的图标。
        var labels = ActualWidth < (Expressions is null ? 410 : 490) ? Visibility.Collapsed : Visibility.Visible;
        ExpressionLabel.Visibility = ActualWidth >= 400 ? Visibility.Visible : Visibility.Collapsed;
        SpeakLabel.Visibility = labels;
        SaveLabel.Visibility = labels;

        if (_monitor is not { } monitor || IsMouseCaptured) return;
        CapScrollToWorkArea(monitor);
        ClampIntoWorkArea();
    }

    /// <summary>
    /// 头尾换行时重算正文空间，至少留一个可读且可滚动的视口。回到短标题时恢复原来可用的高度。
    /// </summary>
    private void CapScrollToWorkArea(MonitorLayout monitor)
    {
        var fixedChrome = ActualHeight - ContentScroll.ActualHeight;
        var available = monitor.HeightDip - 16 - fixedChrome;
        var preferred = _userShellHeight is { } height
            ? height - fixedChrome : Math.Min(420, MaxShellHeight - fixedChrome);
        ContentScroll.MaxHeight = Math.Max(1, Math.Floor(Math.Min(available, Math.Max(60, preferred))));
    }

    /// <summary>把整个窗口夹回它所在显示器的工作区（探针 U-23 的那条零越界）。</summary>
    private void ClampIntoWorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (!IsVisible || _monitor is not { } monitor || !WindowRects.TryGet(handle, out var rect)) return;
        var origin = new ScreenPoint(rect.Left, rect.Top);
        var placed = monitor.Clamp(origin, rect.Width, rect.Height);
        if (placed != origin) TransientWindow.MoveTo(handle, placed, ZBand.Topmost);
    }

    // === 键与关停 ============================================================

    private static ForegroundWindow ExternalForeground()
    {
        var foreground = ForegroundWindow.Current();
        return foreground.BelongsToThisProcess ? default : foreground;
    }

    // RegisterHotKey 在通知到达前就吃掉了按键。必须在拾语接过焦点（含 IME 和菜单）时
    // 立即注销，不能在回调里猜测编辑器想做什么，再替它执行一次 Esc。
    private void OnInputClaimed(object? sender, EventArgs e)
    {
        ReleaseEscape();
        UpdateHint();
    }

    private bool CanHoldEscape(ForegroundWindow foreground)
    {
        if (!IsVisible || !foreground.IsSomething || foreground != _triggerForeground
            || InputManager.Current.IsInMenuMode
            || Keyboard.FocusedElement is TextBoxBase { IsReadOnly: false } or PasswordBox or MenuItem
            || Application.Current.Windows.OfType<Window>().Any(w => w != this && (w.IsActive || w.IsKeyboardFocusWithin)))
        {
            return false;
        }

        return foreground.CanLendEscape();
    }

    private void RefreshEscape(ForegroundWindow foreground)
    {
        if (!CanHoldEscape(foreground))
        {
            ReleaseEscape();
        }
        else if (!_escapeEligible)
        {
            // 被其他程序占用时只试一次，不在每次前台哨都申请新热键。
            _escapeEligible = true;
            _escape.Hold();
        }

        UpdateHint();
    }

    private void ReleaseEscape()
    {
        _escapeEligible = false;
        _escape.Release();
    }

    private void OnGlobalEscape()
    {
        // 前台切换与已经排队的 WM_HOTKEY 可能交错。过期通知不能操作背后的面板。
        if (!_escape.IsHeld || !CanHoldEscape(ExternalForeground()))
        {
            ReleaseEscape();
            return;
        }

        OnEscape();
    }

    private void EndPresentation()
    {
        _foregroundTick?.Stop();
        if (Application.Current is { } app) app.Activated -= OnInputClaimed;
        InputManager.Current.EnterMenuMode -= OnInputClaimed;
        ReleaseEscape();
        _pointerOnPanel = false;
        _presentation++;
        DiscardCardSession();
        AbandonTranslation();
        ResetCopyLabel();
        _speech?.Stop();
    }

    private void Dismiss()
    {
        EndPresentation();
        // 钉只挡自动收起；走到这里就是用户点了明确的去处（×、Esc 第二击、去设置）。关即取消钉。
        Pinned = false;
        UpdatePinVisual();
        CloseTemplateList();

        // Instant hide. A fade here reads as jank on a layered window — the
        // text drops out before the tinted sheet does (the user's own words:
        // "先没有字体，再一个灰板") — and the system's Win+V panel, the
        // benchmark for this exact surface, also pops shut with no exit.
        Hide();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Dismiss();

    // --- 钉住（用户需求 2026-10-19）：钉着就不自动收起，一直在屏幕上 -----------------

    /// <summary>钉着时不走任何自动收起；Esc 第一击先取消钉，第二击才关（同反向输入框）。</summary>
    private bool Pinned { get; set; }

    private void OnPinToggle(object sender, RoutedEventArgs e)
    {
        if (Pinned)
        {
            Unpin();
        }
        else
        {
            Pin();
        }
    }

    private void Pin()
    {
        Pinned = true;
        UpdatePinVisual();
    }

    private void Unpin()
    {
        Pinned = false;
        UpdatePinVisual();
    }

    private void UpdatePinVisual()
    {
        PinGlyphFull.Visibility = Pinned ? Visibility.Visible : Visibility.Collapsed;
        PinGlyphEmpty.Visibility = Pinned ? Visibility.Collapsed : Visibility.Visible;
        var state = Pinned ? "已钉住：面板保持显示 · 点一下取消" : "钉住，面板保持显示";
        PinButton.ToolTip = state;
        AutomationProperties.SetName(PinButton, state);
        AutomationProperties.SetItemStatus(PinButton, Pinned ? "已钉住" : "未钉住");
        UpdateHint();
    }

    /// <summary>指针悬在面板上（自动收起的例外之一）。</summary>
    private void OnPanelMouseEnter(object sender, MouseEventArgs e) => _pointerOnPanel = true;

    /// <summary>指针离开面板。</summary>
    private void OnPanelMouseLeave(object sender, MouseEventArgs e) => _pointerOnPanel = false;

    /// <summary>
    /// 面板可见期间的前台哨（用户需求 2026-10-20：不钉时点别处即收）：
    /// 前台换成别的应用、指针不在面板上、翻译已结算（不在流式中）——收起。
    /// 钉住优先。可见才跑，收起即停。
    /// </summary>
    private void OnForegroundTick(object? sender, EventArgs e)
    {
        var foreground = ExternalForeground();
        ObserveForeground(foreground);
        if (IsVisible) RefreshEscape(foreground);
    }

    private void ObserveForeground(ForegroundWindow foreground)
    {
        if (!IsVisible || !foreground.IsSomething) return;
        if (!_triggerForeground.IsSomething)
        {
            // 托盘菜单收起的瞬间可能没有外部前台。第一个有效目标只是基线，不算切换。
            _triggerForeground = foreground;
            return;
        }

        // 停止保留下来的半篇仍可复制、编辑或重试；不因等待过程中换过前台就丢掉。
        if (foreground != _triggerForeground && !Pinned && !_pointerOnPanel && _streaming is null && !Stopped)
        {
            Dismiss();
        }
    }

    private async void OnSwapDirection(object sender, RoutedEventArgs e)
    {
        // async void 逃出去的异常是进程级崩溃（O-05）。翻译失败本身已被
        // 会话收敛成状态文字；这里的 catch 罩的是换向组装路径上的意外。
        try
        {
            // An echo retry may already have changed the pair on screen.
            var current = _session?.CurrentRequest ?? new TranslationRequest(_original, _target) { SourceLanguage = _source };
            var next = current.SwapDirection();
            (_source, _target) = (next.SourceLanguage, next.TargetLanguage);
            UpdateDirectionLabel(next);
            await RunTranslation();
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationFailed, failure, ("swap", 1));
            ShowError(TranslationUserErrorMapper.Describe(failure, failure.Message));
        }
    }

    private void UpdateDirectionLabel(TranslationRequest? attempt = null)
    {
        // 源语言未声明时用本地文字系统先验代替"自动识别"占位——纯码位
        // 统计，不产生请求，流式照旧。猜不出（纯数字之类）才退回占位。
        var request = attempt ?? new TranslationRequest(_original, _target)
        {
            SourceLanguage = _source,
        };

        // 语言名统一中文（票 22 头部）：设置值与先验短名同过一张映射表，
        // 认识不了的原样显示。
        var source = request.SourceLanguage
            ?? LanguageGuess.FromText(_original).LanguageName
            ?? "自动识别";

        SourceLabel.Text = LanguageDisplay.Name(source);
        TargetLabel.Text = LanguageDisplay.Name(request.TargetLanguage);
    }

    protected override void OnClosed(EventArgs e)
    {
        EndPresentation();
        base.OnClosed(e);
    }

    /// <summary>Lets the application close it for real on shutdown.</summary>
    public void CloseForGood() => Close();
}
