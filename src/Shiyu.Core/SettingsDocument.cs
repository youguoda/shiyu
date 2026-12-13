using System.Text;
using System.Text.Json;

namespace Shiyu.Core;

/// <summary>Structural checks shared by startup, live edits and overwrite
/// preflight. No provider activation or credential processing.</summary>
internal static class SettingsDocument
{
    private static readonly JsonSerializerOptions ReadOptions = new() { AllowDuplicateProperties = false };
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    public static string? ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        return ReadText(stream);
    }

    // Never turn damaged bytes in an exclusion or path into replacement
    // characters. Keep BOM detection for files saved by older Windows editors.
    public static string? ReadText(Stream stream)
    {
        try
        {
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static AppSettings? Read(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json, ReadOptions);
            return settings is not null && Usable(settings) ? settings : null;
        }
        catch (JsonException)
        {
            // expected: neither the JSON nor a parser diagnostic belongs in the log.
            return null;
        }
    }

    // Missing top-level properties keep their historical constructor defaults.
    // Templates and saved providers already have per-item recovery policies.
    // An unusable exclusion rule, on the other hand, must never be dropped.
    public static bool Usable(AppSettings s)
        => s is
        {
            TargetLanguage: not null,
            AutoBackupFolder: not null, AutoBackupPassword: not null, DataDirectoryOverride: not null,
            CaptureHotkey: not null, ClipboardTranslateHotkey: not null, QuickBarHotkey: not null,
            LibraryHotkey: not null, ReverseInputHotkey: not null,
            BarActions: not null, ExclusionRules: not null,
        }
        && s.BarActions.All(id => id is not null)
        && s.ExclusionRules.All(rule => rule is not null && Enum.IsDefined(rule.Kind)
            && !string.IsNullOrWhiteSpace(rule.Value))
        && s.HasValidServiceFields() && Enum.IsDefined(s.Theme) && Enum.IsDefined(s.ContentFontSize)
        && Finite(s.BarLeft) && Finite(s.BarTop) && Finite(s.BarWidth) && Finite(s.BarHeight)
        && Finite(s.PanelWidth) && Finite(s.PanelMaxHeight) && Finite(s.ReverseWidth) && Finite(s.ReverseMaxHeight)
        && (s.ActiveLibrary is null
            ? s.PendingLibrary is null
            : Bound(s.ActiveLibrary, allowEmpty: false)
                && (s.PendingLibrary is null || Bound(s.PendingLibrary, allowEmpty: true)));

    private static bool Finite(double? value) => value is null || double.IsFinite(value.Value);

    private static bool Bound(LibraryBinding binding, bool allowEmpty)
        => !string.IsNullOrWhiteSpace(binding.Directory) && !string.IsNullOrWhiteSpace(binding.FolderId)
            && (binding.DatabaseId is null ? allowEmpty : !string.IsNullOrWhiteSpace(binding.DatabaseId));
}
