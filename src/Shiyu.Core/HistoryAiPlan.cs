namespace Shiyu.Core;

/// <summary>
/// Immutable scope of one user decision. A null action is a translation batch.
/// Retain only IDs for skipped entries, and never carry a key into the view.
/// </summary>
public sealed class HistoryAiPlan
{
    private sealed record Destination(string BaseUrl, string Model, string? Preset, string? Source, string? Target);

    private readonly Destination _destination;
    public AgentActionKind? Action { get; }
    public string Origin => KeyOrigin.Of(_destination.BaseUrl);
    public string Model => _destination.Model;
    public string? SourceLanguage => _destination.Source;
    public string? TargetLanguage => _destination.Target;
    public IReadOnlyList<long> SelectedIds { get; }
    public IReadOnlyList<Entry> Sources { get; }
    public int Excluded { get; }
    public int Skipped => SelectedIds.Count - Sources.Count;

    private HistoryAiPlan(AppSettings settings, AgentActionKind? action, IReadOnlyList<Entry> ordered,
        CancellationToken cancellation)
    {
        Action = action;
        _destination = Target(settings);
        SelectedIds = Array.AsReadOnly(ordered.Select(row => row.Id).ToArray());
        var candidates = ordered.Where(row => row.Kind == EntryKind.Text && !string.IsNullOrWhiteSpace(row.Text)
            && (action is not null || (row.TranslatedFrom is null && row.Expression is null)));
        var (allowed, excluded) = CaptureGate.SplitSendable(candidates, settings.BuildExclusionPolicy(), cancellation);
        Excluded = excluded;
        Sources = Array.AsReadOnly(allowed.Select(row => new Entry(row.Id, row.Text, row.SourceApp,
            DateTimeOffset.FromUnixTimeMilliseconds(row.CreatedAt.ToUnixTimeMilliseconds()))
        {
            TranslatedFrom = row.TranslatedFrom,
            Expression = row.Expression,
        }).ToArray());
    }

    public static HistoryAiPlan Create(AppSettings settings, AgentActionKind? action, IReadOnlyList<Entry> ordered,
        CancellationToken cancellation = default) => new(settings, action, ordered, cancellation);

    private Destination Target(AppSettings settings) => new(settings.BackendBaseUrl.TrimEnd('/'),
        settings.BackendModel, ProviderPresets.ResolveFor(settings)?.Id,
        Action is null ? settings.SourceLanguage : null, Action is null ? settings.TargetLanguage : null);

    public bool MatchesTarget(AppSettings settings) => _destination == Target(settings);

    public bool Matches(HistoryAiPlan other) => Action == other.Action && _destination == other._destination
        && Excluded == other.Excluded && SelectedIds.SequenceEqual(other.SelectedIds) && Sources.SequenceEqual(other.Sources);

    internal static bool SameSource(Entry expected, Entry current)
        => current.Id == expected.Id && current.Text == expected.Text && current.Kind == expected.Kind
            && current.SourceApp == expected.SourceApp && current.TranslatedFrom == expected.TranslatedFrom
            && current.Expression == expected.Expression
            && current.CreatedAt.ToUnixTimeMilliseconds() == expected.CreatedAt.ToUnixTimeMilliseconds();
}
