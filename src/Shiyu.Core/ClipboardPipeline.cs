using System.Text;

namespace Shiyu.Core;

/// <summary>
/// Turns clipboard changes into entries. Recording is greedy: every copy is
/// kept, regardless of what any later filter decides about the badge. The one
/// exception is exclusion, which is not a filter at all — excluded content is
/// never written down in the first place.
/// </summary>
public sealed partial class ClipboardPipeline : IDisposable
{
    private readonly IClipboardMonitor _clipboard;
    private readonly EntryStore _store;
    private readonly TimeProvider _clock;
    private ExclusionPolicy _exclusions;
    private readonly ImageArchive? _images;
    private readonly SourceIconCache? _icons;

    /// <summary>
    /// Raised after an entry is recorded, when its content is the kind a user
    /// might want translated. Raised from here rather than from the window so
    /// the ordering that matters — excluded content never reaches the badge —
    /// is settled in one place and can be tested.
    /// </summary>
    public event Action<string, string?>? BadgeDeserved;

    /// <summary>
    /// Raised when an image could not be saved. The user is told rather than
    /// left with a copy that silently never appeared.
    /// </summary>
    public event Action<string>? ImageFailed;

    /// <summary>
    /// 一张图记下了（评审 2026-10-16 F-07）：条目号与整张图的 PNG，给后台认字用——图刚解码完就在手里，不必
    /// 再从磁盘读一遍。在线程池上触发；订阅方自己排队，别在这里干重活。
    /// </summary>
    public event Action<long, byte[]>? ImageRecorded;

    /// <summary>Completes when any in-flight image work has finished.</summary>
    public Task Idle { get; private set; } = Task.CompletedTask;

    public ClipboardPipeline(
        IClipboardMonitor clipboard,
        EntryStore store,
        TimeProvider clock,
        ExclusionPolicy exclusions,
        ImageArchive? images = null,
        SourceIconCache? icons = null)
    {
        _clipboard = clipboard;
        _store = store;
        _clock = clock;
        _exclusions = exclusions;
        _images = images;
        _icons = icons;
        _clipboard.Changed += OnClipboardChanged;
    }

    /// <summary>
    /// Swaps in a new set of rules. Takes effect from the very next copy, so a
    /// user who adds a rule does not have to restart before it protects them.
    /// </summary>
    public void UseExclusions(ExclusionPolicy exclusions) => _exclusions = exclusions;

    /// <summary>
    /// Whether copied file lists are recorded. Off means a file copy leaves
    /// no entry — the choice is "not recorded", never "recorded and hidden".
    /// </summary>
    public bool RecordFiles { get; set; } = true;

    /// <summary>Whether copied images are recorded. Text is always recorded.</summary>
    public bool RecordImages { get; set; } = true;

    /// <summary>
    /// Whether a copy that deserves a badge is offered one (「翻译徽标」, user
    /// request 2026-10-13). Off changes nothing about recording: the entry is
    /// written either way, only <see cref="BadgeDeserved"/> stays quiet.
    /// </summary>
    public bool OfferBadges { get; set; } = true;

    /// <summary>
    /// 暂停记录（评审 2026-10-16 F-06）：暂停期间到的复制既不落库、也不弹徽标。按复制那一刻的时间判定，
    /// 到点即恢复，不等任何定时器。
    /// </summary>
    public RecordingPause? Pause { get; set; }

    // The monitor delivers notifications serially. Decide adjacency here, not
    // after decoding, when the database may be missing or past the neighbour.
    private bool _lastWasImage;
    private long _lastWallMs = long.MinValue;
    private long _lastSortMs = long.MinValue;

    // Only the serial image task chain reads or writes the fingerprint.
    private long _lastImageFingerprint;

    private void OnClipboardChanged(ClipboardSnapshot snapshot)
    {
        // 暂停记录：照收通知，不留痕迹（评审 2026-10-16 F-06）。
        var received = _clock.GetUtcNow();
        if (Pause?.IsPaused(received) == true)
        {
            return;
        }

        // Checked first, and before anything is written or even read back:
        // excluded content must leave no trace at all, not a trace that is
        // later filtered out of view.
        if (_exclusions.Excludes(snapshot))
        {
            return;
        }

        var files = snapshot.Files is { Count: > 0 } paths ? paths : null;
        var image = files is null && _images is not null ? snapshot.Image : null;
        if ((files is not null && !RecordFiles) || (image is not null && !RecordImages))
        {
            return;
        }

        var followsImage = _lastWasImage;
        var at = ArrivalTime(received, image is not null);
        _lastWasImage = image is not null;

        // The copy is now definitely going to be an entry, so this is the
        // moment to make sure its source application has a cached icon — the
        // executable is at hand and alive. Ensure swallows its own failures;
        // recording never depends on it.
        _icons?.Ensure(snapshot.SourceApp, snapshot.SourceExePath);

        if (image is not null)
        {
            Idle = Idle.ContinueWith(
                _ => RecordImage(image, snapshot.SourceApp, at, followsImage),
                TaskScheduler.Default).Unwrap();
            return;
        }

        // Synchronous copies must not wait behind an image. If one intervened,
        // the newest database row cannot be evidence of a repeat.
        var newest = followsImage ? null : _store.MostRecent();
        if (files is not null)
        {
            if (newest is { Kind: EntryKind.Files } && newest.Files.SequenceEqual(files))
            {
                _store.Touch(newest.Id, at);
                return;
            }

            _store.AppendFiles(files, snapshot.SourceApp, at);
            Log.Event(LogEvent.ClipboardRecorded, ("kind", (int)EntryKind.Files), ("count", files.Count));
            return;
        }

        RecordText(snapshot, at, newest);
    }

    // Storage orders by millisecond then row id. Only image -> synchronous
    // writes can reverse that tie. Give the latter the next slot until the
    // clock catches up; a real backwards clock adjustment resets the offset.
    private DateTimeOffset ArrivalTime(DateTimeOffset received, bool image)
    {
        var wall = received.ToUnixTimeMilliseconds();
        var minimum = _lastSortMs + (_lastWasImage && !image ? 1 : 0);
        _lastSortMs = wall < _lastWallMs ? wall : Math.Max(wall, minimum);
        _lastWallMs = wall;
        return DateTimeOffset.FromUnixTimeMilliseconds(_lastSortMs);
    }

    private void RecordText(ClipboardSnapshot snapshot, DateTimeOffset now, Entry? newest)
    {
        // A single user copy can raise more than one clipboard notification,
        // because applications publish several formats in turn. Collapsing a
        // repeat of the newest entry keeps those phantom duplicates out of the
        // history; a repeat that is not adjacent still earns its own entry, so
        // the chronology stays honest.
        if (newest is not null && newest.Kind == EntryKind.Text && newest.Text == snapshot.Text)
        {
            _store.Touch(newest.Id, now);
            Offer(snapshot);
            return;
        }

        _store.Append(
            snapshot.Text,
            snapshot.SourceApp,
            now,
            WithinLimit(snapshot.Html),
            WithinLimit(snapshot.Rtf));
        Log.Event(LogEvent.ClipboardRecorded, ("kind", (int)EntryKind.Text));
        Offer(snapshot);
    }

    private async Task RecordImage(IClipboardImage image, string? sourceApp, DateTimeOffset at, bool followsImage)
    {
        try
        {
            // Decode and fingerprint first: a repeated publication (the same
            // copy announced in several clipboard formats in turn) is dropped
            // here, before its stored forms are encoded.
            var prepared = await image.PrepareAsync();

            if (followsImage && prepared.Fingerprint != 0 && _lastImageFingerprint == prepared.Fingerprint)
            {
                return;
            }

            var rendered = await prepared.EncodeAsync();

            var path = _images!.Save(rendered.FullPng, at);

            var entry = _store.AppendImage(
                $"图片 {rendered.Width}×{rendered.Height}",
                rendered.ThumbnailPng,
                path,
                sourceApp,
                at,
                rendered.Width,
                rendered.Height);
            _lastImageFingerprint = rendered.Fingerprint;
            Log.Event(
                LogEvent.ClipboardRecorded,
                ("kind", (int)EntryKind.Image), ("width", rendered.Width), ("height", rendered.Height));
            ImageRecorded?.Invoke(entry.Id, rendered.FullPng);
        }
        catch (Exception failure)
        {
            _lastImageFingerprint = 0;
            // A failed image must not take the application down, and must not
            // vanish without a word either — the user saw themselves copy it.
            Log.Event(LogEvent.ClipboardImageFailed, failure);
            ImageFailed?.Invoke(failure.Message);
        }
    }

    /// <summary>
    /// The ceiling on a stored formatted form. A whole-page copy can be
    /// megabytes; keeping it would bloat the database for a formatting nobody
    /// will paste back, so past that the plain text stands alone.
    /// </summary>
    private const int FormattedLimitBytes = 512 * 1024;

    private static string? WithinLimit(string? formatted)
        => formatted is { Length: > 0 } && Encoding.UTF8.GetByteCount(formatted) <= FormattedLimitBytes
            ? formatted
            : null;

    private void Offer(ClipboardSnapshot snapshot)
    {
        if (OfferBadges && ContentClassifier.DeservesBadge(snapshot.Text))
        {
            BadgeDeserved?.Invoke(snapshot.Text, snapshot.SourceApp);
        }
    }

    public void Dispose() => _clipboard.Changed -= OnClipboardChanged;
}
