namespace Shiyu.Core;

/// <summary>
/// 设置保存失败的专用异常（O-20）。用专用类型而不是让 IOException
/// 裸逃，是因为两条边界都要靠它守住：
/// 调用方能精确地把它和别的 IO 噪音分开，翻成一句"保存失败"；
/// 而抛出它本身就证明 store 拒绝了这次改动——内存与磁盘仍然一致，
/// 绝没有"内存已改、磁盘没写"的中间态。
/// </summary>
public sealed class SettingsSaveException : Exception
{
    public SettingsSaveException(string path, Exception inner)
        : base($"设置没能写入磁盘（{Path.GetFileName(path)}），本次改动没有生效。", inner)
    {
    }

    internal SettingsSaveException(string message) : base(message)
    {
    }
}

/// <summary>Legacy quarantine-and-default load. Not for opening a library.</summary>
public sealed record SettingsLoadResult(SettingsStore Store, string? QuarantinedPath)
{
    // A caller that opens a library must not interpret a sharing violation
    // as a fresh install: the unreadable file may point at another drive.
    public bool Unavailable { get; init; }
}

/// <summary>No writable store on failure. A retry must reread the original file.</summary>
public sealed record StartupSettings(SettingsStore? Store, bool InvalidContent = false);

/// <summary>
/// 设置的唯一写入口（O-20/O-07 的根治）。此前每个写入方手里都攥着一份
/// 完整快照整份写回，最后保存的一方获胜，别处改的字段被旧值悄悄抹掉；
/// 现在所有写入都是"在最新值上做增量"：mutate 拿到的一定是磁盘真值，
/// 写盘成功后 Current 才前进，随后广播 <see cref="Changed"/>。
///
/// 一处刻意的例外：环境变量旁路（如 SHIYU_RELAY_URL）叠加在
/// <see cref="Current"/> 上供一切读取，但从不落盘、也从不出现在 mutate
/// 面前——探针改道不该被第一次随手保存写进用户的设置文件。
/// </summary>
public sealed class SettingsStore
{
    private readonly object _gate = new();
    private readonly Func<AppSettings, AppSettings>? _bypass;
    private LiveHotkeys? _hotkeys;

    /// <summary>磁盘真值：mutate 看到的、Save 写下的，就是它。</summary>
    private AppSettings _disk;

    /// <summary>叠加旁路后的值：Current 对外给出的。缓存而非每次现算，Current 的读频繁而旁路几乎不变。</summary>
    private AppSettings _effective;

    /// <summary>当前生效的设置（磁盘真值 + 旁路叠加）。</summary>
    public AppSettings Current
    {
        get { lock (_gate) { return _effective; } }
    }

    /// <summary>
    /// 每次成功写入后广播最新生效值。在锁外触发：处理器里若再调
    /// <see cref="Update"/> 不该死锁，而读 <see cref="Current"/> 本来就另有锁。
    /// </summary>
    public event Action<AppSettings>? Changed;

    /// <param name="bypass">非持久化旁路：Current 叠加其结果，磁盘与 mutate 永远只见真值。</param>
    public SettingsStore(AppSettings initial, Func<AppSettings, AppSettings>? bypass = null)
    {
        _disk = initial;
        _bypass = bypass;
        _effective = bypass is null ? initial : bypass(initial);
    }

    /// <summary>Report only committed registrations, not a pending key or a configured string alone.</summary>
    public HotkeyStatus HotkeyStatusFor(HotkeyAction action)
    {
        lock (_gate)
        {
            if (KeyMap.Combination(action, _effective) is not { } key) return HotkeyStatus.Unset;
            if (_hotkeys is null) return HotkeyStatus.Unverified;
            return _hotkeys.Holds(action, key) ? HotkeyStatus.Active : HotkeyStatus.Unavailable;
        }
    }

    /// <summary>One committed snapshot for the entire tray menu. Pending,
    /// conflicting, unset and unverified keys must not advertise a shortcut.</summary>
    public IReadOnlyDictionary<HotkeyAction, string> RegisteredHotkeys()
    {
        lock (_gate) return _hotkeys?.Snapshot() ?? new Dictionary<HotkeyAction, string>();
    }

    /// <summary>
    /// 宿主启动时在消息窗口线程接一次。改键和写盘须在同一提交边界内完成，
    /// 不能等 Changed 后再抢键；探针不接。注册表仍由宿主在退出时统一释放。
    /// </summary>
    public IReadOnlyList<string> AttachHotkeys(
        Func<HotkeyBinding, Action, IDisposable?> register, IReadOnlyDictionary<HotkeyAction, Action> actions)
    {
        lock (_gate)
        {
            if (_hotkeys is not null)
            {
                throw new InvalidOperationException("全局快捷键已经接入。");
            }

            _hotkeys = new LiveHotkeys(register, actions);
            return _hotkeys.Start(_effective);
        }
    }

    /// <summary>Only a missing file means a new installation. Moving an invalid
    /// file away here would turn the next retry into a first run and discard the
    /// selected library and the user's recording exclusions.</summary>
    public static StartupSettings ReadForStartup(string path, Func<AppSettings, AppSettings>? bypass = null,
        bool requireExisting = false)
    {
        string? json;
        try
        {
            json = SettingsDocument.ReadFile(path);
        }
        catch (Exception failure) when (!requireExisting && failure is FileNotFoundException or DirectoryNotFoundException)
        {
            // expected: a first run, not the gap between a failed read and a repair.
            return new(new SettingsStore(new AppSettings(), bypass));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // expected: leave the file in place for an explicit retry.
            return new(null);
        }

        return json is not null && AppSettings.TryParse(json, out var parsed)
            ? new(new SettingsStore(parsed, bypass))
            : new(null, InvalidContent: true);
    }

    /// <summary>For callers explicitly accepting a reset, retain the old file
    /// beside the default settings. Startup must use ReadForStartup instead.</summary>
    public static SettingsLoadResult Load(string path, Func<AppSettings, AppSettings>? bypass = null)
    {
        var loaded = ReadForStartup(path, bypass);
        if (loaded.Store is { } store) return new(store, null);
        if (!loaded.InvalidContent)
            return new SettingsLoadResult(new SettingsStore(new AppSettings(), bypass), null) { Unavailable = true };

        var quarantined = path + ".bad-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        try
        {
            File.Move(path, quarantined);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // expected: an unquarantined file must not be overwritten on startup.
            return new SettingsLoadResult(new SettingsStore(new AppSettings(), bypass), null) { Unavailable = true };
        }

        return new SettingsLoadResult(new SettingsStore(new AppSettings(), bypass), quarantined);
    }

    /// <summary>
    /// 在最新磁盘真值上应用 <paramref name="mutate"/>，写盘成功后更新
    /// Current 并广播。改键注册失败或写盘失败（占用/无权限）抛
    /// <see cref="SettingsSaveException"/>，Current 原地不动——内存与磁盘
    /// 要么都改、要么都没改。
    /// </summary>
    /// <returns>广播时刻的最新生效值（含旁路叠加）。</returns>
    public AppSettings Update(Func<AppSettings, AppSettings> mutate, string path)
    {
        lock (_gate)
        {
            var updated = mutate(_disk);
            if (!SettingsDocument.Usable(updated))
                throw new SettingsSaveException("设置内容不完整或无效，本次改动没有生效。");
            var effective = _bypass is null ? updated : _bypass(updated);
            using var change = _hotkeys?.Prepare(_effective, effective);
            try
            {
                updated.Save(path);
            }
            catch (IOException failure)
            {
                throw new SettingsSaveException(path, failure);
            }
            catch (UnauthorizedAccessException failure)
            {
                throw new SettingsSaveException(path, failure);
            }

            _disk = updated;
            _effective = effective;
            change?.Commit();
        }

        // 锁外广播，且广播与返回的都是此刻的最新生效值：处理器里若再
        // Update（窄条钉一类的级联改动），后触发的广播就不会比先触发的旧。
        var latest = Current;
        Changed?.Invoke(latest);
        return latest;
    }
}
