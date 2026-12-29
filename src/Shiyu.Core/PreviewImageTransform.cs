namespace Shiyu.Core;

/// <summary>
/// 预览工作台的图片缩放算术（用户实录 2026-10-20 的锚点漂移）：绕光标缩放，
/// 放大上限 8 倍，供预览缩放共用。
/// </summary>
public static class PreviewImageTransform
{
    public const double MaxScale = 8.0;
}
