#if DEBUG
namespace Shiyu.Windows;

public sealed partial class WindowsClipboardImage
{
    // Same decode, shrink, encode and fingerprint pipeline, no OpenClipboard.
    public static WindowsClipboardImage ProbePng(byte[] bytes) => new(bytes, isPng: true);
}
#endif
