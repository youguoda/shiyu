using System.Windows.Controls;
using System.Windows.Automation;
using Shiyu.Core;

namespace Shiyu.App;

internal static class ExpressionUi
{
    internal static ExpressionFilter? Filter(int subtypeIndex) => subtypeIndex switch
    {
        5 => ExpressionFilter.All,
        6 => ExpressionFilter.Terms,
        _ => null,
    };

    internal static string Label(ExpressionInfo pair) => pair.IsTerm ? "术语" : "双语表达";

    internal static string Feedback(ExpressionSave result) => result switch
    {
        ExpressionSave.Saved => "已保存双语表达",
        ExpressionSave.Existing => "已有相同的双语表达",
        ExpressionSave.Invalid => "原文和译文均不能为空",
        ExpressionSave.Excluded => "来源或内容命中排除规则，未保存",
        ExpressionSave.Removed => "已移除配对，译文和收藏状态不变",
        _ => "表达已变化，请重新打开",
    };

    internal static ExpressionSave? Save(ExpressionBook book, string original, string translation, string? sourceApp,
        Button button, TextBlock status)
    {
        try
        {
            var result = book.Save(original, translation, sourceApp);
            status.Text = result == ExpressionSave.Saved ? "已收藏 · 可在历史中编辑" : Feedback(result);
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            if (result is ExpressionSave.Saved or ExpressionSave.Existing)
            {
                button.IsEnabled = false;
                AutomationProperties.SetName(button, "已保存双语表达");
            }
            return result;
        }
        catch (Exception failure)
        {
            Log.Event(LogEvent.TranslationLogFailed, failure, ("expression", 1));
            status.Text = "保存失败，可重试";
            return null;
        }
    }
}
