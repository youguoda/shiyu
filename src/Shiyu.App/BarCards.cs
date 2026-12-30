using System.IO;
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
    /// Work a freshly built card is waiting on: the file preview's path. Image
    /// thumbnails are no longer decoded for the whole page — a card decodes its
    /// 240px placeholder only when realized (or previewed), see
    /// <see cref="EnsureThumbnail"/>. Drained into one background batch per
    /// append; results land only while the generation they were captured in
    /// still describes the list on screen.
    /// </summary>
    private readonly record struct CardBackfill(BarCard Card, string? PreviewPath);

    private readonly List<CardBackfill> _pendingBackfills = [];

    /// <summary>Drops every in-flight card backfill: the list they described is gone.</summary>
    private readonly BackfillGate _cardBackfills = new();

    private BarCard CardFor(Entry entry, IReadOnlySet<long> thumbnailIds, HistoryQuery? query,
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

        // 图片缩略图不再在整页绑定时读取/解码（10WH 懒解码）：卡片只记下数据库里有没有这张
        // 图的缩略图（一次轻量查询），上屏（容器 realized）或打开预览时才从数据库按 id 取字节
        // 解 240px 占位并交给 RequestSharpImage 决定是否升级原图。文件预览仍走后台回填。
        var previewPath = entry.Kind == EntryKind.Files
            && FileEntries.PreviewImagePath(entry.Files) is { } candidate
            && !fileRows[0].Dead
                ? candidate
                : null;

        // 图片原图的存在性同样走缓存（O-36 补漏）：未知按「在」渲染，后台
        // FileStatusBatch 探到真结果后由 PatchExistence 原地改正。
        FileVerdict? originalVerdict = entry.Kind == EntryKind.Image
            && entry.OriginalPath is { Length: > 0 } originalPath
                ? paths.Read(originalPath)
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
            HasStoredThumbnail = entry.Kind == EntryKind.Image && thumbnailIds.Contains(entry.Id),
            StoredThumbnailPng = null,
            OriginalPath = entry.OriginalPath,
            HasOriginal = entry.Kind == EntryKind.Image
                && entry.OriginalPath is { Length: > 0 }
                && originalVerdict?.Exists != false,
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

        if (previewPath is not null)
        {
            _pendingBackfills.Add(new CardBackfill(card, previewPath));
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
    /// 的，滚不到的卡既不补缩略图也不解原图（10WH 懒解码）。原图过了保留期的，照旧显示缩略图。
    /// </summary>
    internal void RequestSharpImage(BarCard card)
    {
        if (card.Kind != EntryKind.Image)
        {
            return;
        }

        // 懒补占位：整页绑定不再解缩略图，卡片第一次上屏（或离屏回收后回到视口）时同步从
        // 数据库按 id 取字节解 240px 占位。原图还在就随后被 sharp 顶掉；原图已不在（保留期/
        // 被删）时这就是最终画面，不会空着。即使 SharpRequested 已为真，只要 Thumbnail 空着
        // 也补一次（队列中的 sharp 落地前先有占位）。
        if (card.Thumbnail is null)
        {
            EnsureThumbnail(card);
        }

        if (card.SharpRequested)
        {
            return;
        }

        if (card.OriginalPath is not { } path || !card.HasOriginal)
        {
            return;
        }

        var epoch = card.BeginSharp();
        var generation = _cardBackfills.Epoch;
        var (boxWidth, scale) = ImageBox();
        double boxHeight = card.ImageHeight;

        _sharpening = _sharpening.ContinueWith(
            _ =>
            {
                // 排队期间列表已经换了，或者卡片已经滚出视口（容器回收释放了它）：这张卡不会再上屏，省下这次解码。
                if (!_cardBackfills.IsCurrent(generation) || card.SharpEpoch != epoch)
                {
                    return;
                }

                var sharp = DecodeToFit(path, card.PixelWidth, card.PixelHeight, boxWidth, boxHeight, scale);
                // 原图读不出（离屏期间过了保留期 / 文件损坏）：退回存储的缩略图，别让重上屏的卡空成占位色。
                var fallback = sharp is null ? DecodeStoredThumbnail(card) : null;

                Dispatcher.BeginInvoke(() =>
                {
                    if (!_cardBackfills.IsCurrent(generation))
                    {
                        return;
                    }

                    if (sharp is not null)
                    {
                        // 代次对不上（卡片已滚出释放 / 又被重新排队）就丢掉，已释放的位图不复活。
                        card.LandSharp(epoch, sharp);
                        return;
                    }

                    if (fallback is not null)
                    {
                        card.LandThumbnail(epoch, fallback);
                    }
                });
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// 懒补一张图片卡的 240px 缩略图占位（10WH）：只在卡片上屏（<c>PrepareTray → RequestSharpImage</c>）
    /// 或打开预览时于 UI 线程调用。已有位图直接返回；数据库里没有缩略图返回 null。压缩字节按需从
    /// 数据库按 id 取（一次主键查找），缓存到卡片上，sharp 落地或离屏回收时释放。
    /// 「有存储缩略图」只是建卡时一次轻量查询的结论（不读字节），真正取不到或解不出时把它改回
    /// false：这张卡上屏后不空等、回收时也不再为它保留位图。
    /// </summary>
    internal ImageSource? EnsureThumbnail(BarCard card)
    {
        if (card.Kind != EntryKind.Image)
        {
            return null;
        }

        if (card.Thumbnail is { } existing)
        {
            return existing;
        }

        if (!card.HasStoredThumbnail)
        {
            return null;
        }

        var png = card.StoredThumbnailPng
            ??= _store.BlobsOf([card.Id]).GetValueOrDefault(card.Id)?.ThumbnailPng;
        if (png is not { Length: > 0 })
        {
            card.HasStoredThumbnail = false;
            return null;
        }

        var decoded = AppIconCache.Decode(png, 0);
        if (decoded is null)
        {
            card.HasStoredThumbnail = false;
            return null;
        }

        card.RestoreThumbnail(decoded);
        return decoded;
    }

    /// <summary>
    /// 存储的缩略图（240 像素宽）：解码结果是冻结的，后台线程与界面线程都可调用。sharp 失败
    /// 兜底时卡片上的压缩字节缓存可能已在 sharp 落地时释放，这里按 id 再从数据库取一次。
    /// </summary>
    private ImageSource? DecodeStoredThumbnail(BarCard card)
    {
        var png = card.StoredThumbnailPng;
        if (png is not { Length: > 0 } && card.HasStoredThumbnail)
        {
            png = _store.BlobsOf([card.Id]).GetValueOrDefault(card.Id)?.ThumbnailPng;
        }

        return AppIconCache.Decode(png, 0);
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
        // 图片缩略图不在整页绑定时读取（10WH 懒解码）：这里只问一次「哪些图片 id 在数据库
        // 里有缩略图」（主键 + 记录头长度，不读 blob 字节），卡片上屏时再按 id 取字节解码。
        var thumbnailIds = _store.ThumbnailIds(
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

            var card = CardFor(entry, thumbnailIds, query, paths);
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
    /// Background work behind one paint: the file preview decodes (frozen on
    /// the pool thread and delivered through the dispatcher) and the existence
    /// probes (paths the cache has no fresh verdict for, recorded back into the
    /// cache and patched into the rows). Image thumbnails are not here any
    /// more — they decode on the UI thread only when a card is realized (or
    /// previewed), see <see cref="EnsureThumbnail"/>.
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
                    var preview = item.PreviewPath is null
                        ? null
                        : DecodeToFit(item.PreviewPath, 0, 0, boxWidth, item.Card.ImageHeight, scale);

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (!_cardBackfills.IsCurrent(generation))
                        {
                            return;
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
            if (card.Kind == EntryKind.Image && card.OriginalPath is { Length: > 0 } originalPath
                && verdicts.TryGetValue(originalPath, out var originalVerdict))
            {
                card.HasOriginal = originalVerdict.Exists;
            }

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
    /// The success feedback: the pressed button becomes a tick for a second,
    /// and — only if the user asked — a sound joins it.
    /// </summary>
    private void Confirm(Button? button, bool succeeded)
    {
        if (button is null)
        {
            return;
        }

        if (!succeeded)
        {
            button.Content = "✗";
            return;
        }

        if (_settings.ActionSound)
        {
            System.Media.SystemSounds.Asterisk.Play();
        }

        var glyph = button.Content;
        button.Content = "✓";

        var restore = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        restore.Tick += (_, _) =>
        {
            restore.Stop();
            button.Content = glyph;
        };
        restore.Start();
    }
}
