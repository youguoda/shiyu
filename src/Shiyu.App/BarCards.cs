using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Shiyu.Core;

namespace Shiyu.App;

internal partial class BarWindow
{
    // --- cards ----------------------------------------------------------------

    /// <summary>
    /// Work a freshly built card is waiting on: its thumbnail bytes, and the
    /// file preview's path. Drained into one background batch per append;
    /// results land only while the generation they were captured in still
    /// describes the list on screen.
    /// </summary>
    private readonly record struct CardBackfill(BarCard Card, byte[]? ThumbnailPng, string? PreviewPath);

    private readonly List<CardBackfill> _pendingBackfills = [];

    /// <summary>Drops every in-flight card backfill: the list they described is gone.</summary>
    private readonly BackfillGate _cardBackfills = new();

    private BarCard CardFor(Entry entry, IReadOnlyDictionary<long, EntryBlobs> blobs, HistoryQuery? query,
        FileStatusBatch paths)
    {
        // Existence and directory-ness come from the cache, never the disk
        // (O-36): an offline UNC path costs an SMB timeout per raw probe, and
        // the bar used to pay it on this thread for every card, every summon.
        // An unknown path renders as alive; the background probe corrects the
        // row in place when it answers.
        var allDead = entry.Kind == EntryKind.Files;
        IReadOnlyList<FileRow> fileRows = [];
        if (entry.Kind == EntryKind.Files)
        {
            var shown = Math.Max(1, _settings.BarFileCount);
            var rows = new List<FileRow>(Math.Min(shown, entry.Files.Count));
            foreach (var path in entry.Files)
            {
                var verdict = paths.Read(path);
                allDead &= verdict is { Exists: false };
                if (rows.Count < shown) rows.Add(new FileRow(path, verdict, _fileIcons));
            }
            fileRows = rows;
        }

        // The thumbnail and the file preview backfill from background decodes
        // (O-36): the row is laid out with the template's colour-block
        // placeholder the moment the data is read, and the pixels arrive when
        // they arrive — the placeholder is the same element at the same size,
        // so nothing shifts when the image lands.
        var thumbnailPng = entry.Kind == EntryKind.Image
            ? blobs.GetValueOrDefault(entry.Id)?.ThumbnailPng
            : null;

        var previewPath = entry.Kind == EntryKind.Files
            && FileEntries.PreviewImagePath(entry.Files) is { } candidate
            && !fileRows[0].Dead
                ? candidate
                : null;

        var card = new BarCard
        {
            Id = entry.Id,
            Kind = entry.Kind,
            Text = entry.Text,
            SourceApp = entry.SourceApp,
            Expression = entry.Expression,
            SearchHits = query?.Highlights(entry),
            Preview = ListPreview.Bar(entry.Text),
            Teaching = PreviewTeaching.For(entry.Kind),
            ShowToolTip = _settings.BarCardTooltips,
            // 类型标签只带信息量（§6.1/U-16）：纯文本/无子类型的译文之外的
            // 空白留给空串——模板据 KindLabelVisibility 整组隐藏。
            KindText = entry.Kind switch
            {
                EntryKind.Image => entry.ImageWidth > 0
                    ? $"图片 · {entry.ImageWidth}×{entry.ImageHeight}"
                    : "图片",
                EntryKind.Files => $"{entry.Files.Count} 个文件",
                _ when entry.Expression is { } pair => ExpressionUi.Label(pair),
                _ => entry.Subtype switch
                {
                    EntrySubtype.Link => "链接",
                    EntrySubtype.Email => "邮箱",
                    EntrySubtype.Color => "颜色",
                    EntrySubtype.LocalPath => "路径",
                    _ => entry.TranslatedFrom is null ? "" : "译文",
                },
            },
            KindGlyph = entry.Kind switch
            {
                EntryKind.Image => "\uE8B9",
                EntryKind.Files => "\uE8B7",
                _ => "\uE8D2",
            },
            UseCount = entry.UseCount,

            // Relative for the scan, absolute for the hover; the usage count
            // lives on the type badge's tooltip (票 39) — a reward read on
            // demand, not an identity worn on the face.
            WhenText = RelativeTime.For(entry.CreatedAt, DateTimeOffset.Now),
            WhenToolTip = $"{entry.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}",
            Icon = _settings.ShowSourceIcons ? _icons.For(entry.SourceApp) : null,
            ShowIcon = _settings.ShowSourceIcons,
            Thumbnail = null,
            OriginalPath = entry.OriginalPath,
            HasOriginal = entry.HasOriginal,
            Subtype = entry.Subtype,
            Files = entry.Files,
            Favorite = entry.Favorite,
            Note = entry.Note,
            GroupBadge = entry.GroupId is { } filedInto && _groupsById.TryGetValue(filedInto, out var pile)
                ? pile.Name
                : null,
            IsTranslation = entry.TranslatedFrom is not null || entry.Expression is not null,
            HasOcrText = entry.OcrText is { Length: > 0 },
            FileRows = fileRows,
            FilePreviewSource = null,
            AllPathsDead = allDead,
            FileCount = entry.Files.Count,
            SwatchBrush = entry.Subtype == EntrySubtype.Color
                && SubtypeColor.TryParse(entry.Text, out var colour)
                ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(colour.A, colour.R, colour.G, colour.B))
                    .FrozenBrush()
                : null,
            TextLines = Math.Max(1, _settings.BarTextLines),
            ImageHeight = Math.Max(24, _settings.BarImageHeight),
            PixelWidth = entry.ImageWidth,
            PixelHeight = entry.ImageHeight,
            IsPinned = entry.IsPinned,
        };

        card.ApplyProtection(_settings);
        ApplyFace(card, hovered: false);

        if (thumbnailPng is { Length: > 0 } || previewPath is not null)
        {
            _pendingBackfills.Add(new CardBackfill(card, thumbnailPng, previewPath));
        }

        return card;
    }

    /// <summary>
    /// Decodes a picture on disk at the width the card's image box needs in
    /// screen pixels (<see cref="CardImageFit"/>; 用户实录 2026-10-14：窄条中
    /// 的图片显示模糊——按固定 320 解码，在 150% 的屏上要放大近一倍).
    /// Used for a file copy made entirely of images, which previews as a
    /// picture (names alone answer "which file", not "what was in it"), and
    /// for an image entry's original. Runs on the thread pool (O-36) — the
    /// file read is disk latency. An unknown size is read from the file header
    /// first, pixels untouched. A missing or unreadable file gives null and the
    /// card keeps what it shows — rows, or the stored thumbnail.
    /// </summary>
    private static BitmapSource? DecodeToFit(
        string path, int pixelWidth, int pixelHeight, double boxWidth, double boxHeight, double scale)
    {
        try
        {
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                using var stream = File.OpenRead(path);
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None)
                    .Frames[0];
                (pixelWidth, pixelHeight) = (frame.PixelWidth, frame.PixelHeight);
            }

            var width = CardImageFit.DecodeWidth(pixelWidth, pixelHeight, boxWidth, boxHeight, scale);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (width < pixelWidth)
            {
                image.DecodePixelWidth = width;
            }

            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception failure) when (
            failure is IOException or UnauthorizedAccessException
            or NotSupportedException or System.IO.FileFormatException)
        {
            // expected: 扩展名长得像图片、内容不是可解码位图，或原图读不出——卡片留着原来那张。
            return null;
        }
    }

    /// <summary>
    /// The image box a card's picture fills: the bar's width (a touch wider
    /// than the real box — better a few pixels more than a blur) and the
    /// screen scale of the monitor the bar is on.
    /// </summary>
    private (double Width, double Scale) ImageBox()
        => (ActualWidth > 0 ? ActualWidth : Width, VisualTreeHelper.GetDpi(this).DpiScaleX);

    /// <summary>Sharp decodes run one after another, never stampeding the pool.</summary>
    private Task _sharpening = Task.CompletedTask;

    /// <summary>
    /// 卡片真正上屏时（容器拿到它）换上按屏幕像素解码的原图（用户实录 2026-10-14：窄条中的
    /// 图片显示模糊）。存下的缩略图只有 240 像素宽，铺满卡片要放大两倍多；原图还在（默认留
    /// 30 天）就按 <see cref="CardImageFit"/> 算出的宽度重解一次。只为上屏的卡做：列表是虚拟化
    /// 的，滚不到的卡不花这份功夫。原图过了保留期的，照旧显示缩略图。
    /// </summary>
    internal void RequestSharpImage(BarCard card)
    {
        if (card.SharpRequested || card.Kind != EntryKind.Image || card.OriginalPath is not { } path || !card.HasOriginal)
        {
            return;
        }

        card.SharpRequested = true;
        var generation = _cardBackfills.Epoch;
        var (boxWidth, scale) = ImageBox();
        double boxHeight = card.ImageHeight;

        _sharpening = _sharpening.ContinueWith(
            _ =>
            {
                // 排队期间列表已经换了：这张卡不会再上屏，省下这次解码。
                if (!_cardBackfills.IsCurrent(generation))
                {
                    return;
                }

                var sharp = DecodeToFit(path, card.PixelWidth, card.PixelHeight, boxWidth, boxHeight, scale);
                if (sharp is null)
                {
                    return;
                }

                Dispatcher.BeginInvoke(() =>
                {
                    if (_cardBackfills.IsCurrent(generation))
                    {
                        card.IsSharp = true;
                        card.Thumbnail = sharp;
                    }
                });
            },
            TaskScheduler.Default);
    }

    // A copy arriving while the bar is on screen normally prepends one row.
    // Retain only the containers for proven matching IDs, never their models:
    // a concurrent edit, changed file status or new marker still needs fresh data.
    private bool CanPrepend(IReadOnlyList<Entry> rows)
    {
        var pins = _pinned.Count;
        var oldCount = pins + _cards.Count;
        if (!IsVisible || !_browser.Filter.IsEmpty || _cards.Count == 0
            || rows.Count < oldCount || rows.Count > oldCount + 1 || rows[pins].IsPinned
            || rows[pins].Id == _cards[0].Id) return false;

        for (var i = 0; i < pins; i++)
            if (!rows[i].IsPinned || rows[i].Id != _pinned[i].Id) return false;
        for (var i = pins + 1; i < rows.Count; i++)
            if (rows[i].IsPinned || rows[i].Id != _cards[i - pins - 1].Id) return false;
        return true;
    }

    private void Rebuild(bool newCopy = false)
    {
        // First: anything still decoding describes a list that is about to be
        // replaced. The gate drops its results; the placeholder state is built
        // into every fresh card anyway.
        _cardBackfills.Invalidate();
        _pendingBackfills.Clear();

        var kept = _selected?.Id;
        if (!newCopy)
        {
            _pinned.Clear();
            _cards.Clear();
        }
        else if (_browser.Loaded.Count == _pinned.Count + _cards.Count)
        {
            // Full first page: the previous tail is now on the next page.
            _cards.RemoveAt(_cards.Count - 1);
        }
        _selected = null;
        BindPage(_browser.Loaded, newCopy);
        PinnedHost.Visibility = _pinned.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCount();
        UpdateEmptyState();

        // 挑卡片时重建不换选中（QA F-06，2026-10-23）：点了第五张、列表恰好重建一次（搜索防抖到点、置顶后重载、
        // 新内容写进来），选中就跳回第一张——接着按 D 删掉的是别人。搜的时候照旧回到第一条：Enter 贴的是最匹配的那条。
        if (KeyFocus != BarKeyboard.Focus.List || kept is not { } id || !SelectId(id))
        {
            EnsureActiveItem();
        }
    }

    /// <summary>选中这一条（它此刻在列表里的话）。</summary>
    private bool SelectId(long id)
    {
        if (VisibleRows.FirstOrDefault(card => card.Id == id) is not { } card)
        {
            return false;
        }

        Select(card);
        return true;
    }

    internal void FollowRecording(RecordingDisplay recording)
        => recording.Bind(this, RecordingNotice, () =>
        {
            if (EmptyHost.Visibility == Visibility.Visible) UpdateEmptyState();
        });

    /// <summary>
    /// The empty panel says which conditions emptied the list — a filter that
    /// ate everything is recoverable, and the words are the recovery map.
    /// </summary>
    private void UpdateEmptyState()
    {
        var empty = _pinned.Count == 0 && _cards.Count == 0;
        EmptyHost.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        if (!empty)
        {
            return;
        }

        var groupName = _selectedGroup is { } picked && _groupsById.TryGetValue(picked, out var group)
            ? group.Name
            : null;

        var copy = EmptyStates.For(CurrentBarFilter(), groupName, _store.Count(),
            recordingPaused: RecordingNotice.Visibility == Visibility.Visible);

        Empty.Title = copy.Headline;
        Empty.Description = copy.Hint;
        EmptyClear.Visibility = copy.OfferClear ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BindPage(IReadOnlyList<Entry> batch, bool newCopy = false)
    {
        // The one payload read per page: only image cards want a thumbnail,
        // so the batch asks for those ids alone rather than dragging payloads
        // through the list query (O-22).
        var blobs = _store.BlobsOf(
            [.. batch.Where(entry => entry.Kind == EntryKind.Image).Select(entry => entry.Id)]);

        // The store orders pinned first, so the partition is one pass: once
        // the first unpinned entry arrives, everything after it is too.
        var pastPinned = !newCopy && _cards.Count > 0;
        var offset = newCopy ? 0 : _pinned.Count + _cards.Count;
        var query = HistoryQuery.Parse(_browser.Query);
        var paths = new FileStatusBatch(_fileProbe);

        for (var i = 0; i < batch.Count; i++)
        {
            var entry = batch[i];
            if (!entry.IsPinned)
            {
                pastPinned = true;
            }

            var card = CardFor(entry, blobs, query, paths);
            card.RowKeyText = BarKeys.RowKey(offset + i + 1);
            if (!newCopy) (pastPinned ? _cards : _pinned).Add(card);
            else if (!pastPinned) _pinned[i] = card;
            else if (i == _pinned.Count) _cards.Insert(0, card);
            else _cards[i - _pinned.Count] = card;
        }

        // Pixels and probe verdicts are the slow half of the page; they run
        // behind the paint that already happened, not ahead of it (O-36).
        RunBackfills(paths);
    }

    /// <summary>
    /// Two background batches behind one paint: the decodes (thumbnails and
    /// file previews, frozen on the pool thread and delivered through the
    /// dispatcher) and the existence probes (paths the cache has no fresh
    /// verdict for, recorded back into the cache and patched into the rows).
    ///
    /// Both carry the generation they were born in; a rebuild anywhere in
    /// between drops everything still in flight, so a recycled row can never
    /// receive a stranger's pixels or a verdict for a list that is gone.
    /// </summary>
    private void RunBackfills(FileStatusBatch paths)
    {
        if (_pendingBackfills.Count > 0)
        {
            var work = _pendingBackfills.ToArray();
            _pendingBackfills.Clear();
            var generation = _cardBackfills.Epoch;
            var (boxWidth, scale) = ImageBox();

            Task.Run(() =>
            {
                foreach (var item in work)
                {
                    if (!_cardBackfills.IsCurrent(generation)) return;
                    // 缩略图按存下的尺寸解（0 = 不强改宽度）：再放大一道只会更糊；上屏后
                    // RequestSharpImage 换上按屏幕像素解的原图。
                    var thumbnail = AppIconCache.Decode(item.ThumbnailPng, 0);
                    var preview = item.PreviewPath is null
                        ? null
                        : DecodeToFit(item.PreviewPath, 0, 0, boxWidth, item.Card.ImageHeight, scale);

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!_cardBackfills.IsCurrent(generation))
                        {
                            return;
                        }

                        // 原图先到了（上屏得早、缩略图排得靠后）：不拿缩略图盖回去。
                        if (thumbnail is not null && !item.Card.IsSharp)
                        {
                            item.Card.Thumbnail = thumbnail;
                        }

                        if (preview is not null)
                        {
                            item.Card.FilePreviewSource = preview;
                        }
                    });
                }
            });
        }

        paths.Resolve(Dispatcher, _cardBackfills, PatchExistence);
    }

    /// <summary>
    /// Lands probe verdicts in the rows already on screen: each row's dead
    /// flag follows its path's verdict, and the card-level "everything is
    /// gone" flag re-reads the cache the probes just filled.
    /// </summary>
    private void PatchExistence(IReadOnlyDictionary<string, FileVerdict> verdicts)
    {
        if (verdicts.Count == 0)
        {
            return;
        }

        foreach (var card in _pinned.Concat(_cards))
        {
            if (card.Kind != EntryKind.Files)
            {
                continue;
            }

            foreach (var row in card.FileRows)
            {
                if (verdicts.TryGetValue(row.FullPath, out var verdict))
                {
                    row.Update(verdict);
                }
            }

            card.AllPathsDead = card.Files.All(path => _fileProbe.Lookup(path) is { Exists: false });
        }
    }

    /// <summary>
    /// The footer's three voices: the count (total, or "3 / 161" when a filter
    /// is on — a paged list cannot count itself), the active filters read out
    /// as tokens（§6.1：footer 读出全部生效筛选——哪些层在起作用，Esc 才
    /// 有去处）, and the Esc hint, which follows the escape stack instead of
    /// asserting one behaviour while another is in force.
    /// </summary>
    private void UpdateFooter()
    {
        if (_feedbackHostOpen || _hintShowing)
        {
            return;
        }

        var total = _store.Count();
        var filtered = _store.CountMatching(_browser.Filter);
        _footerCount = _browser.Filter.IsEmpty && filtered == total ? $"共 {total} 条" : $"{filtered} / {total} 条";
        RefreshEscapeHint();
    }

    private string _footerCount = string.Empty;

    // 悬停、钉住等只更新提示，不重复查库。
    private void RefreshEscapeHint()
    {
        if (_feedbackHostOpen || _hintShowing || _footerCount.Length == 0) return;
        var tokens = FilterTokens();
        var hint = BarKeyboard.EscapeHint(NextBarEscape());
        CountLabel.Text = tokens.Count == 0
            ? $"{_footerCount} · {hint}"
            : $"{_footerCount} · {hint} · {string.Join(" · ", tokens)}";
    }

    /// <summary>Every filter layer in force, as footer tokens. The query stays in its box; only its presence is named.</summary>
    private List<string> FilterTokens()
    {
        var parts = new List<string>();

        if (_kindIndex > 0)
        {
            parts.Add(_kindIndex switch
            {
                1 => "类型：文本",
                2 => "类型：图片",
                3 => "类型：文件",
                _ => "类型",
            });
        }

        if (_subtypeIndex > 0)
        {
            parts.Add(_subtypeIndex switch
            {
                1 => "子类型：链接",
                2 => "子类型：邮箱",
                3 => "子类型：颜色",
                4 => "子类型：路径",
                5 => "双语表达",
                6 => "术语",
                _ => "子类型",
            });
        }

        if (_selectedTag != AnyTag)
        {
            parts.Add($"标签「{_selectedTag}」");
        }

        if (SearchBox.Text.Length > 0)
        {
            parts.Add("搜索");
        }

        if (FavoriteOnly.IsChecked == true)
        {
            parts.Add("只看收藏");
        }

        if (_selectedGroup is { } picked && _groupsById.TryGetValue(picked, out var pile))
        {
            parts.Add($"分组「{pile.Name}」");
        }

        return parts;
    }

    private void UpdateCount() => UpdateFooter();

    /// <summary>Whether a feedback row is on show (and owns the footer).</summary>
    private bool _feedbackHostOpen;

    private System.Windows.Threading.DispatcherTimer? _feedbackTimer;

    private IReadOnlyList<(Entry Entry, string? Group)>? _undoPending;

    /// <summary>
    /// One feedback row at a time; an undo keeps it on show for the full five
    /// seconds the user was promised, a plain confirmation leaves quickly.
    /// A pending L2 key hint rides the same row（§5.2：一句话教一个键）.
    /// </summary>
    private void ShowFeedback(string text, IReadOnlyList<(Entry Entry, string? Group)>? undo = null)
    {
        // 普通提示不能覆盖删除的撤销入口，也不能延长它的截止时间。
        if (undo is null && _undoPending is not null)
        {
            _pendingKeyHint = null;
            return;
        }

        _feedbackTimer?.Stop();
        _hintShowing = false;
        _feedbackHostOpen = true;
        _undoPending = undo;

        if (_pendingKeyHint is { } hint)
        {
            text = $"{text} · {hint}";
            _pendingKeyHint = null;
        }

        FeedbackLabel.Text = text;
        UndoButton.Visibility = undo is null ? Visibility.Collapsed : Visibility.Visible;
        FeedbackHost.Visibility = Visibility.Visible;
        CountLabel.Visibility = Visibility.Collapsed;

        _feedbackTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = undo is null ? TimeSpan.FromSeconds(1.6) : TimeSpan.FromSeconds(5),
        };
        _feedbackTimer.Tick += (_, _) => ClearFeedback();
        _feedbackTimer.Start();
    }

    private void ClearFeedback()
    {
        _feedbackTimer?.Stop();
        _feedbackTimer = null;
        _feedbackHostOpen = false;
        _undoPending = null;
        FeedbackHost.Visibility = Visibility.Collapsed;
        CountLabel.Visibility = Visibility.Visible;
        UpdateFooter();
    }

    private void OnUndoDelete(object sender, RoutedEventArgs e) => RestoreUndo();

    private void RestoreUndo()
    {
        if (_undoPending is not { } items)
        {
            return;
        }

        foreach (var (entry, group) in items)
        {
            // Re-filing by group name recreates the group if it went away
            // mid-window, which is the same promise delete made about entries.
            SelfWrite(() => _store.ImportEntry(entry, group));
        }

        ClearFeedback();
        ReloadData();
        ShowFeedback($"已恢复 {items.Count} 条");
    }

    // --- first-use hints ---------------------------------------------------------

    private readonly FirstUseHints _firstUseHints = new(AppPaths.DataDirectory);
    private readonly MouseKeyHints _mouseKeyHints = new(AppPaths.DataDirectory);

    /// <summary>Whether the footer is currently teaching instead of counting.</summary>
    private bool _hintShowing;

    /// <summary>L2 待说的一句（§5.2）：随动作自己的反馈一行说出，或由反馈行代说。</summary>
    private string? _pendingKeyHint;

    private void ShowFirstUseHint()
    {
        if (_feedbackHostOpen) return;
        _hintShowing = true;
        FeedbackLabel.Text = _firstUseHints.Text();
        UndoButton.Visibility = Visibility.Collapsed;
        FeedbackHost.Visibility = Visibility.Visible;
        CountLabel.Visibility = Visibility.Collapsed;
    }

    private void DismissFirstUseHint()
    {
        if (!_hintShowing)
        {
            return;
        }

        _hintShowing = false;
        FeedbackHost.Visibility = Visibility.Collapsed;
        CountLabel.Visibility = Visibility.Visible;
        UpdateFooter();
    }

    private readonly StoreRefresh _storeRefresh;

    private void LoadForShow()
    {
        _storeRefresh.Begin();
        RunRefresh(_refreshPolicy.Shown());
    }

    private void SelfWrite(Action write) => _storeRefresh.SelfWrite(write);

    private void OnCardsScrolled(object sender, ScrollChangedEventArgs e)
    {
        // Scrolling says the user has moved on: a hover preview goes, a
        // held-space preview answers to its key alone.
        RunPreviewCommand(_previewPolicy.Scrolled());

        // Only the list containing the last loaded row can request more.
        // On a full page of pins this is NOT the empty regular list, whose
        // initial zero extent would otherwise fetch pages without scrolling.
        var tail = _cards.Count == 0 ? PinnedList : Cards;
        if (!_storeRefresh.Active || !_browser.HasMore || sender != tail || !tail.HasItems
            || e.ViewportHeight <= 0 || e.ExtentHeight <= 0
            || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 400)
        {
            return;
        }

        var added = _browser.LoadMore();
        if (added > 0)
        {
            BindPage(_browser.Loaded.TakeLast(added).ToList());
        }
    }

    private void ReloadData()
    {
        // Show begins a subscription before the window becomes visible.
        // A dialog completing after dismissal may still call this method.
        if (!_storeRefresh.Active) return;
        RefreshTagChoices();
        RefreshGroups();
        NoteColdPhase("facets");
        var filter = CurrentBarFilter();
        if (filter == _browser.Filter)
        {
            _browser.Reset();
        }
        else
        {
            _browser.Filter = filter;
        }

        NoteColdPhase("page");
        UpdateFilterChrome();
        Rebuild(CanPrepend(_browser.Loaded));
    }

    /// <summary>
    /// The newest entry in view and active (the policy's ScrollToNewest).
    /// A rebuild alone leaves the virtualized list at its old pixel offset:
    /// a bar once scrolled to the bottom reloaded straight back there,
    /// paging every page in again on the way, and showed the oldest records
    /// (用户实录 2026-10-04).
    ///
    /// The offset is queued on the ScrollViewer, whose queue runs before the
    /// ScrollChanged that would have reported the stale bottom: no page is
    /// fetched for a position the list is about to leave (probe bar-newest
    /// holds it — one page loaded afterwards, not the whole history).
    /// </summary>
    private void ScrollToNewest()
    {
        // The list's own viewer is the first one down its template; the
        // cards' text boxes nest theirs deeper.
        Tree.FindDescendant<ScrollViewer>(PinnedList)?.ScrollToTop();
        Tree.FindDescendant<ScrollViewer>(Cards)?.ScrollToTop();
        Select(VisibleRows.FirstOrDefault());
    }

    private void RemoveCard(BarCard card)
    {
        // A preview of a card that no longer exists is a panel describing a
        // ghost; it comes down before the row does.
        if (_preview is { IsVisible: true, CardId: var shown } && shown == card.Id)
        {
            // 卡片正在被删：钉着的预览也强制收起——钉着一张已删条目的预览是幽灵。
            _preview.TakeDown(force: true);
            RunPreviewCommand(_previewPolicy.Escape());
        }

        TakeDownPinnedPreviewsOf(card.Id);

        var inRest = _cards.IndexOf(card);
        if (inRest >= 0)
        {
            _cards.RemoveAt(inRest);
        }
        else
        {
            _pinned.Remove(card);
        }

        if (_pinned.Count == 0)
        {
            PinnedHost.Visibility = Visibility.Collapsed;
        }

        // Remove is in-place; the item formerly at 11 may now answer to 0.
        // Do not rebuild the other rows or change the scroll position.
        var count = Math.Min(BarKeys.NumberedRows, _pinned.Count + _cards.Count);
        for (int i = 0; i < count; i++) RowAt(i).RowKeyText = BarKeys.RowKey(i + 1);
    }

    /// <summary>
    /// A tray button's in-flight ✓/✗ feedback. Keyed per button so a second
    /// click during the flash, or a tray close/reopen that keeps the same
    /// buttons, can never make an older timer restore "✓" as if it were the
    /// original glyph (appa01-F005).
    /// </summary>
    private sealed class ConfirmFlash
    {
        public object? Original { get; init; }
        public System.Windows.Threading.DispatcherTimer? Timer { get; set; }
        public int Generation { get; set; }
    }

    private readonly ConditionalWeakTable<Button, ConfirmFlash> _confirmFlashes = new();

    /// <summary>
    /// The action feedback: the pressed button becomes ✓ or ✗ for a second
    /// and then returns to its own glyph, and — only if the user asked — a
    /// sound joins a success. The failure glyph used to stay forever, across
    /// tray close/reopen, until the button was rebound.
    /// </summary>
    internal void Confirm(Button? button, bool succeeded)
    {
        if (button is null)
        {
            return;
        }

        if (succeeded && _settings.ActionSound)
        {
            System.Media.SystemSounds.Asterisk.Play();
        }

        var flash = _confirmFlashes.GetValue(button, b => new ConfirmFlash { Original = b.Content });
        flash.Timer?.Stop();

        // A repeat click while ✓/✗ is on screen reuses the face captured
        // before the first flash instead of capturing the feedback glyph.
        var generation = ++flash.Generation;
        button.Content = succeeded ? "✓" : "✗";

        var restore = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        flash.Timer = restore;
        restore.Tick += (_, _) =>
        {
            restore.Stop();
            if (flash.Generation != generation)
            {
                return;
            }

            flash.Timer = null;
            _confirmFlashes.Remove(button);
            button.Content = flash.Original;

            // Ctrl may have been pressed or released during the flash: the
            // tray skipped this button while it showed ✓/✗, so re-apply the
            // current hint face to the restored glyph.
            for (var parent = VisualTreeHelper.GetParent(button); parent is not null;
                 parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is ActionTray tray)
                {
                    tray.ShowHints(_keyHintsOn);
                    break;
                }
            }
        };
        restore.Start();
    }
}
