using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Shiyu.Windows;

/// <summary>
/// File-type icons by extension, asked of the shell once per extension and
/// never per row — a full list would otherwise stall scrolling on system
/// calls. Uses the attribute-based lookup, so an icon is obtainable even for
/// paths that no longer exist.
/// </summary>
public sealed class FileTypeIcons
{
    private const uint ShgfiUseFileAttributes = 0x00000010;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeNormal = 0x00000080;

    private const int Capacity = 256;
    private readonly Dictionary<(bool Folder, string Extension), Task<ImageSource?>> _cache = [];
    private readonly Func<bool, string, ImageSource?> _extract;
    private readonly TaskScheduler _scheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default).ExclusiveScheduler;

    public FileTypeIcons() : this(Extract) { }

    internal FileTypeIcons(Func<bool, string, ImageSource?> extract) => _extract = extract;

    /// <summary>
    /// Share pending work as well as frozen results across the bar and previews.
    /// The shell sees a type only. Never test the path or load a shell icon
    /// on the dispatcher; serialize misses so a file batch can't flood the pool.
    /// </summary>
    public Task<ImageSource?> ForAsync(string path, bool isDirectory)
    {
        var extension = isDirectory ? "" : Path.GetExtension(path).ToLowerInvariant();
        var key = (isDirectory, extension);
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
            if (_cache.Count >= Capacity)
            {
                // Don't evict unfinished work: another request would enqueue it again.
                var completed = _cache.FirstOrDefault(pair => pair.Value.IsCompleted);
                if (completed.Value is null) return Task.FromResult<ImageSource?>(null);
                _cache.Remove(completed.Key);
            }
            return _cache[key] = Task.Factory.StartNew(() => _extract(isDirectory, extension),
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, _scheduler);
        }
    }

    private static ImageSource? Extract(bool directory, string extension)
    {
        try
        {
            var info = new NativeMethods.ShFileInfo();
            var result = NativeMethods.SHGetFileInfoW(
                directory ? "folder" : "file" + extension,
                directory ? FileAttributeDirectory : FileAttributeNormal,
                ref info,
                (uint)Marshal.SizeOf<NativeMethods.ShFileInfo>(),
                NativeMethods.ShgfiIcon | NativeMethods.ShgfiLargeIcon | ShgfiUseFileAttributes);

            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                NativeMethods.DestroyIcon(info.hIcon);
            }
        }
        catch (Exception)
        {
            // expected: 图标取不到/转不成位图——没有图标而已。
            return null;
        }
    }
}
