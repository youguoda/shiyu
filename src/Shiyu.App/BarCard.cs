using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App;

/// <summary>
/// One card's view state. A class rather than a record because selection is
/// mutable and the card's own highlight follows it.
/// </summary>
internal sealed class BarCard : INotifyPropertyChanged
{
    public long Id { get; init; }

    public EntryKind Kind { get; init; }

    /// <summary>The full text, kept for copying; the card shows the clamped preview.</summary>
    public required string Text { get; init; }

    public string? SourceApp { get; init; }
    public ExpressionInfo? Expression { get; init; }
    public string? ExpressionPreview => Expression is { } pair ? TranslationLogText.OneLine(pair.Original) : null;

    public IReadOnlyList<SearchHighlight>? SearchHits { get; init; }
    public Visibility SearchVisibility => SearchHits is { Count: > 0 } || Expression is not null
        ? Visibility.Visible : Visibility.Collapsed;

    public string Preview { get; init; } = string.Empty;

    /// <summary>
    /// What the preview panel's teach row shows for this card: key caps with
    /// short actions, the drag step naming this kind's own destination
    /// (<see cref="PreviewTeaching"/>).
    /// </summary>
    public IReadOnlyList<TeachStep> Teaching { get; init; } = [];

    /// <summary>
    /// The card-hint setting (bar.card-tooltips): controls the preview panel's
    /// teach row. The card itself carries no system tooltip any more — closing
    /// one mid-show twice left blank shells over the list (2026-10-05).
    /// </summary>
    public bool ShowToolTip { get; init; } = true;

    public string KindText { get; init; } = string.Empty;

    /// <summary>
    /// 纯文本卡不显示类型标签（§6.1/U-16）：左上扫读位只留给带信息量的
    /// 标签——"链接""图片 · 1920×1080""3 个文件"。空文本即整组隐藏。
    /// </summary>
    public Visibility KindLabelVisibility => string.IsNullOrEmpty(KindText)
        ? Visibility.Collapsed
        : Visibility.Visible;

    /// <summary>
    /// The facet glyph beside the kind word (票 39): the same IconGlyph family
    /// the header's type chips use, so a facet and its actions never draw two
    /// symbols for one idea.
    /// </summary>
    public string KindGlyph { get; init; } = string.Empty;

    /// <summary>How often this entry has been used; shown on hover only (票 39).</summary>
    public int UseCount { get; init; }

    /// <summary>
    /// The type badge's tooltip: the word, plus the usage count the badge
    /// itself no longer carries — the number is a reward, not an identity.
    /// </summary>
    public string KindToolTip => UseCount > 0
        ? $"{KindText}{Environment.NewLine}用过 {UseCount} 次"
        : KindText;

    public string WhenText { get; init; } = string.Empty;

    /// <summary>The absolute stamp (and usage count) behind the relative one.</summary>
    public string WhenToolTip { get; init; } = string.Empty;

    private string? _rowKeyText;

    /// <summary>
    /// The number key that pastes this row, when it is one of the first ten
    /// displayed rows; null otherwise. Assigned from display position.
    /// </summary>
    public string? RowKeyText
    {
        get => _rowKeyText;
        set
        {
            if (_rowKeyText == value) return;
            _rowKeyText = value;
            Changed(nameof(RowKeyText));
        }
    }

    public ImageSource? Icon { get; init; }

    /// <summary>「来源图标」开着（用户需求 2026-10-14）：图标那一格在不在卡片上。</summary>
    public bool ShowIcon { get; init; } = true;

    private ImageSource? _thumbnail;

    /// <summary>
    /// The card's thumbnail. Arrives late by design (O-36): the row is built
    /// with the placeholder colour block the template already paints, and the
    /// decode lands here from a background thread when it is ready — the
    /// property mutates in place so the row does not have to be rebuilt
    /// around it.
    /// </summary>
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            _thumbnail = value;
            Changed(nameof(Thumbnail));
        }
    }

    /// <summary>
    /// 已经要过按屏幕像素解码的原图（用户实录 2026-10-14：窄条中的图片显示模糊）：容器回收后
    /// 再拿到这张卡，不重复排队。容器回收释放原图时一并复位，重上屏再重新排队。
    /// </summary>
    internal bool SharpRequested { get; private set; }

    /// <summary><see cref="Thumbnail"/> 已是按屏幕像素解码的原图：晚到的缩略图不再盖上去。</summary>
    internal bool IsSharp { get; private set; }

    private byte[]? _storedThumbnailPng;
    private bool _hasStoredThumbnail;

    /// <summary>
    /// 数据库里存着这张图的缩略图（一次轻量查询判定，不读 blob 字节）：离屏回收后凭它
    /// 从数据库按 id 重新取字节、重解 240px 占位。由建卡时的 <c>ThumbnailIds</c> 结果设置；
    /// 旧测试/手工卡直接把非空 <see cref="StoredThumbnailPng"/> 放上来也自动视为有存储。
    /// </summary>
    internal bool HasStoredThumbnail
    {
        get => _hasStoredThumbnail;
        set => _hasStoredThumbnail = value;
    }

    /// <summary>
    /// 存储的缩略图（240 像素宽的 PNG 压缩字节），只作为卡片 realized（或打开预览）期间的
    /// 缓存：上屏时从数据库按 id 取回解一次 240px 占位，sharp 落地或离屏回收后即置空。
    /// 整页未上屏的卡不再常驻压缩字节，绑定页面时也不再解码缩略图位图。
    /// </summary>
    internal byte[]? StoredThumbnailPng
    {
        get => _storedThumbnailPng;
        set
        {
            _storedThumbnailPng = value;
            if (value is { Length: > 0 })
            {
                _hasStoredThumbnail = true;
            }
        }
    }

    private int _sharpEpoch;

    /// <summary>
    /// 原图请求的代次：每发起一次或释放一次都会 +1。后台解码回到界面时只有代次仍对得上
    /// 才许落进 <see cref="Thumbnail"/>——卡片滚出视口、容器回收释放之后，旧请求的迟到结果
    /// 不会把已经放掉的位图又挂回来；滚回来重新排队的请求也不会被旧结果顶掉。
    /// </summary>
    internal int SharpEpoch => System.Threading.Volatile.Read(ref _sharpEpoch);

    /// <summary>发起一次原图解码，返回结果必须对上的代次。</summary>
    internal int BeginSharp()
    {
        SharpRequested = true;
        return System.Threading.Interlocked.Increment(ref _sharpEpoch);
    }

    /// <summary>
    /// 容器回收（卡片滚出视口）时释放这张卡在屏上用的位图：有存储缩略图的卡把当前显示位图
    /// （sharp 或 240px 缩略图占位）和压缩字节缓存一起放掉，并作废在途请求——整页 40–100 张
    /// 图片的缩略图位图/字节不再常驻。回到视口由 <c>PrepareTray → RequestSharpImage</c> 从
    /// 数据库按 id 重新取字节解 240px 占位，再按需重解 sharp。
    /// 没有存储缩略图可退回的卡保持 #14 旧行为：保留 sharp 位图（宁可多占一点，也不让卡片
    /// 再上屏空着）；非 sharp 时只复位请求与代次，不动已落下的兜底缩略图。
    /// </summary>
    internal void ReleaseSharp()
    {
        if (!HasStoredThumbnail)
        {
            if (IsSharp)
            {
                return;
            }

            System.Threading.Interlocked.Increment(ref _sharpEpoch);
            SharpRequested = false;
            return;
        }

        System.Threading.Interlocked.Increment(ref _sharpEpoch);
        SharpRequested = false;
        IsSharp = false;
        Thumbnail = null;
        StoredThumbnailPng = null;
    }

    /// <summary>离屏回收后既没有 sharp 也没有缩略图位图：回到视口先补存储缩略图。</summary>
    internal bool NeedsThumbnailPlaceholder => Thumbnail is null && HasStoredThumbnail;

    /// <summary>把存储的缩略图放回卡上（只补空位，不顶替已到位或已清晰的图）。</summary>
    internal bool RestoreThumbnail(ImageSource thumbnail)
    {
        if (Thumbnail is not null)
        {
            return false;
        }

        Thumbnail = thumbnail;
        return true;
    }

    /// <summary>代次与请求仍有效：结果可以落进这张卡。</summary>
    internal bool AwaitsSharp(int epoch) => SharpRequested && SharpEpoch == epoch;

    /// <summary>把按屏幕像素解码的原图落到卡上；请求已作废或已被释放时返回 false。</summary>
    internal bool LandSharp(int epoch, ImageSource sharp)
    {
        if (!AwaitsSharp(epoch))
        {
            return false;
        }

        IsSharp = true;
        Thumbnail = sharp;
        // sharp 落地后不再需要压缩字节缓存：离屏回收后从数据库按 id 重取。
        StoredThumbnailPng = null;
        return true;
    }

    /// <summary>
    /// 原图解不出来（离屏期间过了保留期 / 文件损坏）时退回存储的缩略图，别让卡片空成一块
    /// 占位色。请求保持「已发起」：原图不在了，重上屏也不再试。
    /// </summary>
    internal bool LandThumbnail(int epoch, ImageSource thumbnail)
    {
        if (!AwaitsSharp(epoch) || IsSharp)
        {
            return false;
        }

        Thumbnail = thumbnail;
        return true;
    }

    public string? OriginalPath { get; init; }

    private bool _hasOriginal;

    /// <summary>
    /// Whether the original image is on disk. Seeded from the shared
    /// <see cref="FileExistenceCache"/> (unknown renders as alive) and
    /// corrected in place when a background probe lands (O-36): the render
    /// path never waits on an SMB timeout for an image card.
    /// </summary>
    public bool HasOriginal
    {
        get => _hasOriginal;
        set
        {
            if (_hasOriginal == value) return;
            _hasOriginal = value;
            Changed(nameof(HasOriginal));
        }
    }

    public EntrySubtype Subtype { get; init; }

    /// <summary>
    /// The entry's formatted forms are deliberately not carried here: rows are
    /// narrow by design (O-22), so an action that pastes or drags with
    /// formatting fetches them from the store at the moment it acts — one
    /// primary-key read for something the user does once, instead of a payload
    /// column on every listed card.
    /// </summary>

    /// <summary>The file rows a file card shows, already clamped to the density knob.</summary>
    public IReadOnlyList<FileRow> FileRows { get; init; } = [];

    private ImageSource? _filePreviewSource;

    /// <summary>
    /// A file copy made entirely of images previews its first file. Like
    /// <see cref="Thumbnail"/>, it backfills from a background decode (O-36):
    /// the border the image sits in is a colour block until then.
    /// </summary>
    public ImageSource? FilePreviewSource
    {
        get => _filePreviewSource;
        set
        {
            _filePreviewSource = value;
            Changed(nameof(FilePreviewSource));
            Changed(nameof(FilePreviewVisibility));
        }
    }

    /// <summary>True when this entry is Shiyu's own kept translation of another.</summary>
    public bool IsTranslation { get; init; }

    public Visibility TranslationVisibility => IsTranslation
        ? Visibility.Visible
        : Visibility.Collapsed;

    /// <summary>图里认出过文字（评审 2026-10-16 F-07）：水印条上多一枚「文」。</summary>
    public bool HasOcrText { get; init; }

    public Visibility OcrBadgeVisibility => HasOcrText
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility FilePreviewVisibility => FilePreviewSource is null
        ? Visibility.Collapsed
        : Visibility.Visible;

    /// <summary>The full capped path list of a file entry, for copying and pasting back.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];

    private bool _favorite;

    /// <summary>Mutates in place: favouriting must not disturb the list around it.</summary>
    public bool Favorite
    {
        get => _favorite;
        set
        {
            _favorite = value;
            Changed(nameof(Favorite));
            // The watermark binds the visibility, not the flag — without this
            // the star never appears, and un-favouriting looks impossible.
            Changed(nameof(FavoriteVisibility));
            Changed(nameof(ProtectionVisibility));
            Changed(nameof(WatermarkVisibility));
        }
    }

    public Visibility FavoriteVisibility => Favorite ? Visibility.Visible : Visibility.Collapsed;

    private string? _groupBadge;

    /// <summary>
    /// The name of the pile this entry was filed into. Mutates in place, like
    /// the favourite flag: filing is organisation, not reordering.
    /// </summary>
    public string? GroupBadge
    {
        get => _groupBadge;
        set
        {
            _groupBadge = value;
            Changed(nameof(GroupBadge));
            Changed(nameof(GroupBadgeVisibility));
            Changed(nameof(WatermarkVisibility));
        }
    }

    public Visibility GroupBadgeVisibility => string.IsNullOrEmpty(GroupBadge)
        ? Visibility.Collapsed
        : Visibility.Visible;

    private string? _note;

    /// <summary>Mutates in place: the note becomes the entry's public face the moment it is saved.</summary>
    public string? Note
    {
        get => _note;
        set
        {
            _note = value;
            Changed(nameof(Note));
        }
    }

    private string _face = string.Empty;

    /// <summary>What the body shows: the note by default, the original on hover.</summary>
    public string Face
    {
        get => _face;        set
        {
            _face = value;
            Changed(nameof(Face));
        }
    }

    private bool _allPathsDead;

    /// <summary>
    /// True when every path of a file entry is gone — the card shows it struck
    /// through and faded. Rendered from the existence cache's verdicts (O-36)
    /// and corrected in place when a background probe lands: the first paint
    /// trusts the cache, because the cache never waits on the disk.
    /// </summary>
    public bool AllPathsDead
    {
        get => _allPathsDead;
        set
        {
            _allPathsDead = value;
            Changed(nameof(AllPathsDead));
        }
    }

    public int FileCount { get; init; }

    /// <summary>The quiet count line under the file rows.</summary>
    public string FileTail => FileCount switch
    {
        0 => string.Empty,
        1 => "1 个项目",
        _ => $"共 {FileCount} 项",
    };

    /// <summary>Links and emails open in the system's default program.</summary>
    public bool IsOpenable => Subtype is EntrySubtype.Link or EntrySubtype.Email;

    /// <summary>The parsed colour of a colour entry, as a frozen brush ready to paint.</summary>
    public Brush? SwatchBrush { get; init; }

    public Visibility SwatchVisibility =>
        SwatchBrush is null ? Visibility.Collapsed : Visibility.Visible;

    public int TextLines { get; init; }

    /// <summary>
    /// The text clamp as a height of whole Content lines — the card body is
    /// Type.Content (票 32/39), so the clamp counts its lines: 31 DIP at the
    /// standard 内容字号, whatever the setting says otherwise (2026-10-09; a
    /// change rebuilds the cards, see BarWindow.ApplySettings).
    /// Visually identical to MaxLines, usable from XAML on this build (see the
    /// template comment).
    /// </summary>
    public double TextMaxHeight
        => TextLines * ThemeManager.Content.ContentLine;

    public int ImageHeight { get; init; }

    /// <summary>The original image's pixel size, for the preview panel's pre-computed shape.</summary>
    public int PixelWidth { get; init; }

    public int PixelHeight { get; init; }

    public bool IsPinned { get; init; }

    // A lock only appears on a favourite or pinned row. Changing protection
    // alone therefore never needs to construct the watermark template.
    public Visibility WatermarkVisibility =>
        Favorite || IsPinned || IsTranslation || HasOcrText || !string.IsNullOrEmpty(GroupBadge)
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// True while delete protection covers this card (票 39's 🔐 corner slot):
    /// the lock watermark binds the visibility, not the flag.
    /// </summary>
    public bool IsProtected => (_protectFavorites && Favorite) || (_protectPinned && IsPinned);

    private bool _protectFavorites;
    private bool _protectPinned;

    public void ApplyProtection(AppSettings settings)
    {
        var wasProtected = IsProtected;
        _protectFavorites = settings.ProtectEntries && settings.ProtectFavorites;
        _protectPinned = settings.ProtectEntries && settings.ProtectPinned;
        if (IsProtected != wasProtected) Changed(nameof(ProtectionVisibility));
    }

    public Visibility ProtectionVisibility => IsProtected
        ? Visibility.Visible
        : Visibility.Collapsed;

    public Visibility IconVisibility => Icon is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// 图标那一格：开关关着就收起，类型与时间往左靠；开着而取不到图标时留着空格（用户需求
    /// 2026-10-14：什么都不放，不再拿拾语的标志顶上）。
    /// </summary>
    public Visibility IconSlotVisibility => ShowIcon ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PinnedVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;

    private bool _isSelected;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            _isSelected = value;
            Changed(nameof(IsSelected));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// A bar or preview row asks for an icon only when WPF actually binds it.
/// Type and existence are initially estimates from the shared path cache.
/// </summary>
internal sealed class FileRow(string path, FileVerdict? verdict, FileTypeIcons icons) : INotifyPropertyChanged
{
    private bool _directory = verdict?.IsDirectory ?? false;
    private Task<ImageSource?>? _icon;

    public string Name { get; } = Path.GetFileName(path) is { Length: > 0 } name ? name : path;
    public string FullPath { get; } = path;
    public bool Dead { get; private set; } = verdict is { Exists: false };
    public ImageSource? Icon
    {
        get
        {
            if (_icon is null)
            {
                _icon = icons.ForAsync(FullPath, _directory);
                if (!_icon.IsCompleted) NotifyWhenReady(_icon);
            }
            return _icon.IsCompletedSuccessfully ? _icon.Result : null;
        }
    }

    private async void NotifyWhenReady(Task<ImageSource?> pending)
    {
        await pending;
        // A late extension icon must never replace a confirmed directory.
        if (_icon == pending) Changed(nameof(Icon));
    }

    public void Update(FileVerdict actual)
    {
        if (_directory != actual.IsDirectory)
        {
            _directory = actual.IsDirectory;
            _icon = null;
            Changed(nameof(Icon));
        }
        if (Dead != !actual.Exists)
        {
            Dead = !actual.Exists;
            Changed(nameof(Dead));
            Changed(nameof(DeadVisibility));
        }
    }

    public Visibility DeadVisibility => Dead ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
