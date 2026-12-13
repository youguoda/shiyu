using System.IO;

namespace Shiyu.Windows;

/// <summary>Read metadata only. Follow directory junctions so changing
/// their destination also invalidates a pending switch.</summary>
public static class LibraryFileId
{
    public static string Read(string path)
    {
        const uint shareReadWriteDelete = 7, openExisting = 3, directorySupport = 0x02000000;
        using var handle = NativeMethods.CreateFileW(path, 0, shareReadWriteDelete, IntPtr.Zero,
            openExisting, directorySupport, IntPtr.Zero);
        if (handle.IsInvalid || !NativeMethods.GetFileInformationByHandle(handle, out var info)
            || (info.IndexHigh == 0 && info.IndexLow == 0))
            throw new IOException("无法识别数据文件或文件夹。");
        return $"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    }
}
