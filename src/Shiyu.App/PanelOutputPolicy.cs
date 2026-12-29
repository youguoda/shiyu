using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 翻译面板的译文区该用哪种排法。单词态（词典布局）与改写类模板固定整段；
/// 其他情况下沿用用户上一次选的逐句对照。用户的 <c>_sentenceMode</c> 本身保留，
/// 下次翻译句子或回到翻译类模板时恢复——隐藏的模式分段不会把状态锁死。
/// </summary>
internal static class PanelOutputPolicy
{
    internal static bool ShowsSentencePairs(bool sentenceMode, bool wordLayout, PromptTemplateKind kind)
        => sentenceMode && !wordLayout && kind == PromptTemplateKind.Translate;
}
