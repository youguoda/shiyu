using System.IO;
using System.Text.Json;

namespace Shiyu.App;

/// <summary>
/// The first-use footer hints: a brand-new user gets told about hover trays,
/// Ctrl key badges and the Enter/number/Esc keyboard model, for the first few
/// summons — and never again once the feature has been used three times (the
/// user has obviously found it) or the summons ran out. State persists beside
/// the history in the data directory, so a reinstall does not nag twice.
/// </summary>
internal sealed class FirstUseHints(string directory)
{
    private sealed record State(int SummonsLeft, int ActionsSeen);

    private readonly string _file = Path.Combine(directory, "hints.json");

    private int _summonsLeft = 5;
    private int _actionsSeen;
    private bool _loaded;
    private int _rotation;

    /// <summary>Whether the next summon should carry a hint.</summary>
    public bool ShowOnSummon
    {
        get
        {
            Load();
            return _summonsLeft > 0;
        }
    }

    /// <summary>Counts one hinted summon down.</summary>
    public void RegisterSummon()
    {
        Load();
        if (_summonsLeft > 0)
        {
            _summonsLeft--;
            Save();
        }
    }

    /// <summary>Counts one real action up; three mean the user has found it.</summary>
    public void RegisterAction()
    {
        Load();
        if (_summonsLeft > 0 && _actionsSeen < 3)
        {
            _actionsSeen++;
            if (_actionsSeen >= 3)
            {
                _summonsLeft = 0;
            }

            Save();
        }
    }

    /// <summary>The hint for this summon; two lines rotate so it stays fresh.</summary>
    public string Text()
    {
        Load();
        return _rotation++ % 2 == 0
            ? "悬停卡片或按住 Ctrl 查看动作"
            : "Enter 粘贴 · 数字键直达 · Esc 分层退出";
    }

    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            if (File.Exists(_file))
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(_file));
                if (state is not null)
                {
                    _actionsSeen = Math.Clamp(state.ActionsSeen, 0, 3);
                    _summonsLeft = _actionsSeen == 3 ? 0 : Math.Clamp(state.SummonsLeft, 0, 5);
                }
            }
        }
        catch (Exception failure) when (
            failure is IOException or UnauthorizedAccessException or JsonException)
        {
            // expected: 提示状态文件坏了或读不了——默认值会重新展示提示，
            // 这严格好过挡住启动。
        }
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(_file, JsonSerializer.Serialize(new State(_summonsLeft, _actionsSeen)));
        }
        catch (Exception failure) when (
            failure is IOException or UnauthorizedAccessException)
        {
            // expected: 与读同一副筹码——提示是锦上添花，绝不关键。
        }
    }
}
