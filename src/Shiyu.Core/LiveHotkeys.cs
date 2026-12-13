namespace Shiyu.Core;

public enum HotkeyStatus { Unset, Unverified, Active, Unavailable }

/// <summary>
/// 只管设置里的常驻键。按组合而不是动作持有注册：两个动作互换按键时，只换回调，
/// 不把键交还给系统。写盘前先占住新增的键，提交才放旧键，失败只放新增的键。
/// </summary>
internal sealed class LiveHotkeys(
    Func<HotkeyBinding, Action, IDisposable?> register,
    IReadOnlyDictionary<HotkeyAction, Action> actions)
{
    private sealed record Held(HotkeyAction Action, IDisposable Registration);
    private Dictionary<HotkeySpec, Held> _active = [];

    public bool Holds(HotkeyAction action, string combination)
        => HotkeySpec.Parse(combination) is { } spec
           && _active.TryGetValue(spec, out var held) && held.Action == action;

    internal IReadOnlyDictionary<HotkeyAction, string> Snapshot()
        => _active.ToDictionary(pair => pair.Value.Action, pair => pair.Key.ToString());

    private IDisposable? Acquire(HotkeyBinding binding)
        => register(binding, () =>
        {
            // 预留中的新键暂不分发；复用组合时也只认已提交的动作。
            if (_active.TryGetValue(binding.Spec, out var held))
            {
                actions[held.Action]();
            }
        });

    /// <summary>启动时没有旧键可退，尽量装好可用的键，逐项说明其余的；不改用户配置。</summary>
    public IReadOnlyList<string> Start(AppSettings settings)
    {
        var (bindings, problems) = HotkeyPlan.Build(settings);
        var warnings = problems.ToList();
        foreach (var binding in bindings)
        {
            if (Acquire(binding) is { } registration)
            {
                _active.Add(binding.Spec, new Held(binding.Action, registration));
            }
            else
            {
                warnings.Add(Conflict(binding) + "请在设置中更换快捷键。");
            }
        }

        return warnings;
    }

    private static string Conflict(HotkeyBinding binding)
        => $"{HotkeyPlan.ActionNames[binding.Action]}的快捷键「{binding.Spec}」注册失败，可能已被占用或由系统保留。";

    public Change? Prepare(AppSettings current, AppSettings candidate)
    {
        if (HotkeyPlan.ActionNames.Keys.All(a => KeyMap.Combination(a, current) == KeyMap.Combination(a, candidate)))
        {
            return null;
        }

        var (bindings, problems) = HotkeyPlan.Build(candidate);
        if (problems.Count > 0)
        {
            throw new SettingsSaveException(string.Join(" ", problems) + " 已保留原设置。");
        }

        var previous = HotkeyPlan.Build(current).Bindings;
        var change = new Change(this);
        try
        {
            foreach (var binding in bindings)
            {
                if (_active.TryGetValue(binding.Spec, out var held))
                {
                    change.Keep(binding, held.Registration);
                }
                else if (!previous.Contains(binding))
                {
                    // 启动时已冲突且这次没改的键不能卡住其他动作的改键。
                    var registration = Acquire(binding);
                    if (registration is null)
                    {
                        var original = _active.FirstOrDefault(p => p.Value.Action == binding.Action).Key;
                        var retained = original is not null ? $"已保留原快捷键「{original}」。"
                            : KeyMap.Combination(binding.Action, current) is null ? "该动作仍未设置快捷键。"
                            : "原设置未变，该动作仍无可用快捷键。";
                        throw new SettingsSaveException(Conflict(binding) + retained);
                    }

                    change.Keep(binding, registration);
                }
            }

            return change;
        }
        catch
        {
            change.Dispose();
            throw;
        }
    }

    internal sealed class Change(LiveHotkeys owner) : IDisposable
    {
        private Dictionary<HotkeySpec, Held> _next = [];

        public void Keep(HotkeyBinding binding, IDisposable registration)
            => _next.Add(binding.Spec, new Held(binding.Action, registration));

        // Commit 之后，待释放的就从“只在候选表里”变成了“只在旧表里”。
        public void Commit() => (owner._active, _next) = (_next, owner._active);

        public void Dispose()
        {
            foreach (var (spec, held) in _next)
            {
                if (!owner._active.ContainsKey(spec))
                {
                    held.Registration.Dispose();
                }
            }
        }
    }
}
