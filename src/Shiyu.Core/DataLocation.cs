using Microsoft.Data.Sqlite;

namespace Shiyu.Core;

/// <summary>Switch libraries on restart. A change of location never copies,
/// migrates or deletes the source library.</summary>
public static class DataLocation
{
    // Pure path handling for interactive edits. Do not access a drive while the user types.
    public static string? Resolve(string? value, string defaultRoot)
    {
        var path = string.IsNullOrWhiteSpace(value) ? defaultRoot : value.Trim();
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return full == Path.GetPathRoot(full) ? null : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // expected: an incomplete path is a normal intermediate state in the editor.
            return null;
        }
    }

    public static bool Same(string left, string right)
        => Resolve(left, "") is { } a && string.Equals(a, Resolve(right, ""),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Called after confirmation and again at startup. Validate an existing folder with a
    /// disposable write and inspect an existing library read-only, without opening EntryStore.</summary>
    public static string? CheckTarget(string directory, bool defaultLocation = false, bool checkWrite = true)
    {
        if (Resolve(directory, "") is not { } folder || !Directory.Exists(folder))
            return "请先创建并选择一个可用的文件夹。";
        var database = Path.Combine(folder, "history.db");
        try
        {
            if (Directory.Exists(database) || new[] { "images", "logs", "updates" }.Any(name => File.Exists(Path.Combine(folder, name))))
                return "文件夹里有与拾语数据同名的文件或目录，请换一个位置。";
            if (File.Exists(database))
            {
                if ((File.GetAttributes(database) & FileAttributes.ReadOnly) != 0) return "历史库为只读，请选择可写的位置。";
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1,
                }.ToString());
                db.Open();
                if (CheckDatabase(db) is { } error) return error;
            }
            else if (new[] { "-wal", "-shm", "-journal" }.Any(suffix => File.Exists(database + suffix)))
                return "只找到历史库的临时文件，请先找回原来的 history.db。";
            else if (!defaultLocation && Directory.EnumerateFileSystemEntries(folder).Any())
            {
                return "请使用空文件夹或已有的拾语历史库，避免与其他文件混用。";
            }

            if (!checkWrite) return null;
            var test = Path.Combine(folder, $".shiyu-{Guid.NewGuid():N}.tmp");
            using var stream = new FileStream(test, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1, FileOptions.DeleteOnClose);
            stream.WriteByte(0);
            stream.Flush(true);
            return null;
        }
        catch (Exception failure) when (IsFull(failure))
        {
            // expected: the volume can fill between directory selection and the test write.
            return FullMessage;
        }
        catch (SqliteException)
        {
            return "无法读取该位置的历史库，请检查文件是否损坏或被占用。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // expected: report an unavailable directory without recording the user's path.
            return "无法读写这个文件夹，请检查权限、磁盘空间或换一个位置。";
        }
    }

    internal const string FullMessage = "磁盘空间不足。请释放空间后重试，或选择其他已有历史库。";
    internal static bool IsFull(Exception failure) =>
        failure is SqliteException { SqliteErrorCode: 13 } // SQLITE_FULL
            or IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) };

    internal static string? CheckDatabase(SqliteConnection database)
    {
        using var query = database.CreateCommand();
        query.CommandTimeout = 1;
        query.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(query.ExecuteScalar());
        if (version > EntryStore.SchemaVersion) return "此历史库由更新版本创建，请先更新拾语。";
        query.CommandText = """
            SELECT COUNT(*) FROM pragma_table_info('entries')
            WHERE name IN ('id','text','source_app','created_at')
              AND EXISTS (SELECT 1 FROM sqlite_schema WHERE type='table' AND name='entries');
            """;
        if (version < 0 || Convert.ToInt32(query.ExecuteScalar()) != 4)
            return "这里的 history.db 不是可识别的拾语历史库。";
        if (version >= 17)
        {
            // A version marker alone is not a usable database. Check the
            // tables that 0.18.5 and later expect before any schema writes.
            query.CommandText = """
                SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name IN
                ('tags','entry_tags','applications','groups','entry_blobs','entries_fts','translation_log');
                """;
            if (Convert.ToInt32(query.ExecuteScalar()) != 7)
                return "历史库缺少必要的数据表，请检查文件或从备份恢复。";
        }
        return null;
    }
}
