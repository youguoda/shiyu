namespace Shiyu.Core;

/// <summary>
/// 首启可选的翻译配置。预选不等于保存；离线示例和重看教学不参与配置。
/// </summary>
public static class OnboardingBackendChoice
{
    /// <summary>这一屏打开时预选哪张卡（只有免费引擎与自备密钥两张可选）。</summary>
    public static TranslationBackendKind Preselect(AppSettings baseline, bool firstRun)
        => baseline.TranslationBackend == TranslationBackendKind.Free
            || (firstRun && !baseline.IsTranslationConfigured)
                ? TranslationBackendKind.Free
                : TranslationBackendKind.OwnKey;

    /// <summary>已打开的表单不应覆盖在设置窗口里刚改过的目标或语言。</summary>
    public static bool CanApply(AppSettings baseline, AppSettings current)
        => current.TranslationBackend == baseline.TranslationBackend
            && current.BackendBaseUrl == baseline.BackendBaseUrl && current.BackendPresetId == baseline.BackendPresetId
            && current.BackendModel == baseline.BackendModel && current.TargetLanguage == baseline.TargetLanguage
            && current.SavedProviders.SequenceEqual(baseline.SavedProviders);
}
