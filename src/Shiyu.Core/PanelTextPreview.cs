using System.Globalization;

namespace Shiyu.Core;

/// <summary>
/// 翻译面板里"只显示一小段、但全文仍要完整保留"的原文预览。
///
/// 原文块（<c>OriginalText</c>）最多只显示两行（<c>MaxHeight=48</c>），
/// ToolTip 在主题样式下也只有 320 宽；把整篇原文塞进去，WPF 会从头到尾
/// 排一遍折行（真实面板实测 100k 字约 164 ms、1MB 约 1.15 s、5MB 约 5.5 s，
/// 悬停 ToolTip 再排 0.35–3.2 s），而屏幕上只露出开头两行。
///
/// 这里只决定"显示什么"：全文仍由调用方存在 <c>_original</c> 里，翻译、
/// 复制、存入历史、翻译记录都读全文。短文本（≤ <see cref="ThresholdChars"/>）
/// 原样返回同一字符串，显示逐字不变。
/// </summary>
public static class PanelTextPreview
{
    /// <summary>截断阈值，与分块预览同一口径：超过 4,000 字的文本才截断显示。</summary>
    public const int ThresholdChars = 4000;

    /// <summary>原文块显示的前缀上限（UTF-16 单元，不含尾部省略号）。</summary>
    public const int OriginalChars = 600;

    /// <summary>ToolTip 的前缀上限（UTF-16 单元，不含尾部省略号与总字数）。</summary>
    public const int ToolTipChars = 300;

    private const char Ellipsis = '…';

    /// <summary>
    /// 原文块的显示文本：≤ <see cref="ThresholdChars"/> 原样返回；更长的文本取前
    /// <see cref="OriginalChars"/> 个 UTF-16 单元再加「…」，不拆代理对、不拆 CRLF。
    /// </summary>
    public static string ForOriginal(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        return text.Length <= ThresholdChars
            ? text
            : Prefix(text, OriginalChars) + Ellipsis;
    }

    /// <summary>
    /// ToolTip 的显示文本：≤ <see cref="ThresholdChars"/> 原样返回；更长的文本取前
    /// <see cref="ToolTipChars"/> 个 UTF-16 单元再加「…（共 N 字）」。总字数按
    /// <see cref="CultureInfo.InvariantCulture"/> 分组（100000 → <c>共 100,000 字</c>），
    /// 不随系统区域设置变化。
    /// </summary>
    public static string ForToolTip(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= ThresholdChars)
        {
            return text;
        }

        var count = text.Length.ToString("N0", CultureInfo.InvariantCulture);
        return Prefix(text, ToolTipChars) + Ellipsis + "（共 " + count + " 字）";
    }

    /// <summary>
    /// 取最多 <paramref name="max"/> 个 UTF-16 单元的前缀：切点落在代理对中间时退一位，
    /// 切点落在 CRLF 中间或正好落在孤立 <c>\r</c> 后时去掉末尾的 <c>\r</c>。
    /// </summary>
    private static string Prefix(string text, int max)
    {
        var end = Math.Min(max, text.Length);
        if (end < text.Length)
        {
            if (end > 0 && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
            {
                end--;
            }

            while (end > 0 && text[end - 1] == '\r')
            {
                end--;
            }
        }

        return text[..end];
    }
}
