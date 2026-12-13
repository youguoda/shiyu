using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiyu.Core;

/// <summary>Everything the user needs to know when a backup cannot proceed.</summary>
public sealed class BackupException(string message) : Exception(message);

public sealed record BackupCounts(int Entries, int Images, long Bytes);

/// <param name="SettingsJson">
/// Overwrite-only, and only when the archive carries settings: the archived
/// settings JSON, handed back unapplied. Import runs on a worker thread;
/// settings belong to the UI, so the caller applies them after the work
/// returns (O-02).
/// </param>
public sealed record BackupImportResult(
    int Added,
    int SkippedExisting,
    int GroupsCreated,
    int ImagesRestored,
    string? SettingsJson = null)
{
    /// <summary>Distinct carried originals that could not be placed after the rows committed.</summary>
    public int ImagesNotRestored { get; init; }
}

/// <summary>
/// One file holding the whole history: entries with every marker, groups,
/// the image originals still on disk, and the settings — optionally sealed
/// under a password.
///
/// The database stays unencrypted on purpose; a backup is different — it
/// leaves the machine, onto drives and clouds the history never visits, and
/// there "nothing to protect" stops being true. Password derivation is
/// PBKDF2-HMAC-SHA256 at 210,000 rounds; the body is AES-GCM in chunks, so
/// gigabyte archives stream without ever sitting whole in memory, and a
/// wrong password fails the first chunk's tag instead of decrypting garbage.
/// </summary>
public static class BackupArchive
{
    public const int KdfIterations = 210_000;

    private const int ChunkSize = 4 * 1024 * 1024;

    private static readonly byte[] Magic = "SHIYUBK1"u8.ToArray();

    public sealed record EntryDto(
        string Text,
        string? SourceApp,
        long CreatedAtMs,
        int Kind,
        string? Thumbnail,
        string? OriginalImage,
        string? Subtype,
        string? Html,
        string? Rtf,
        string[] Files,
        bool Pinned,
        bool Favorite,
        string? Note,
        int UseCount,
        string[] Tags,
        string? Group)
    {
        // Optional additions to format 1. Older archives have neither the words
        // nor the original dimensions. An empty string is a completed OCR pass.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OcrText { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ImageWidth { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ImageHeight { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ExpressionInfo? Expression { get; init; }

        // 1-based position of a preceding row in this archive, never a local DB id.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int OriginalNumber { get; init; }
    }

    public sealed record GroupDto(string Name, string? Icon, int Position, bool Hidden);

    public sealed record ManifestDto(int Format, long CreatedAtMs, int Entries, int Images, bool Encrypted);

    /// <summary>
    /// Writes the archive. <paramref name="passwordUtf16"/> is the password
    /// as UTF-16LE bytes — the caller keeps it in no string — and is wiped
    /// here, the only place it is ever read.
    /// </summary>
    public static BackupCounts Export(
        string targetPath,
        EntryStore store,
        string imagesDirectory,
        string? settingsJson,
        byte[]? passwordUtf16,
        IProgress<string>? progress = null)
    {
        string? owned = null;
        try
        {
            var staging = Path.Combine(Path.GetDirectoryName(targetPath) ?? "", $".shiyu-{Guid.NewGuid():N}.staging");
            int entries, images;
            long length;
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = staging;
                // Never put a plaintext copy beside an encrypted backup (the
                // destination can be synced). The private spool dies on close.
                using var spool = passwordUtf16 is null ? null : new FileStream(
                    Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
                using (var zip = new ZipArchive(spool ?? output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    (entries, images) = WriteContents(zip, store, imagesDirectory, settingsJson, progress);
                    var manifest = new ManifestDto(
                        1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), entries, images,
                        passwordUtf16 is not null);
                    WriteJson(zip, "manifest.json", manifest);
                }

                if (spool is not null)
                {
                    spool.Position = 0;
                    Seal(spool, output, passwordUtf16!, progress);
                }
                output.Flush(flushToDisk: true);
                length = output.Length;
            }

            File.Move(staging, targetPath, overwrite: true);
            owned = null;
            return new BackupCounts(entries, images, length);
        }
        catch (Exception failure) when (DataLocation.IsFull(failure))
        {
            // expected: only the private staging file has been written.
            throw new BackupException("磁盘空间不足，导出未完成。原有备份未替换，请释放空间后重试。");
        }
        finally
        {
            if (passwordUtf16 is not null)
            {
                Array.Clear(passwordUtf16);
            }
            if (owned is not null) File.Delete(owned);
        }
    }

    private static (int Entries, int Images) WriteContents(
        ZipArchive zip, EntryStore store, string imagesDirectory, string? settingsJson, IProgress<string>? progress)
    {
        var groups = store.Groups()
            .Select(group => new GroupDto(group.Name, group.Icon, group.Position, group.Hidden))
            .ToList();
        WriteJson(zip, "groups.json", groups);

        if (settingsJson is not null)
        {
            var entry = zip.CreateEntry("settings.json");
            using var raw = entry.Open();
            raw.Write(Encoding.UTF8.GetBytes(settingsJson));
        }

        var dtos = new List<EntryDto>();
        var exportedOriginals = new Dictionary<long, int>();
        var imageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = 0;

        // Walked by id cursor: OFFSET paging would re-read the whole table once
        // per page, which at export sizes is the difference between reading the
        // library and re-reading it a thousand times. Payloads ride along — an
        // export is exactly the read that wants them.
        long afterId = 0;
        while (true)
        {
            var page = store.EntriesWithBlobsAfter(afterId, 200);
            if (page.Count == 0)
            {
                break;
            }

            afterId = page[^1].Id;

            foreach (var entry in page)
            {
                var original = entry.OriginalPath is { Length: > 0 } path && File.Exists(path)
                    ? Path.GetFileName(path)
                    : null;
                if (original is not null && imageNames.Add(original))
                {
                    zip.CreateEntryFromFile(
                        Path.Combine(imagesDirectory, original), "images/" + original,
                        CompressionLevel.Optimal);
                }

                dtos.Add(new EntryDto(
                    entry.Text,
                    entry.SourceApp,
                    entry.CreatedAt.ToUnixTimeMilliseconds(),
                    (int)entry.Kind,
                    entry.ThumbnailPng is { } thumb ? Convert.ToBase64String(thumb) : null,
                    original,
                    entry.Subtype == EntrySubtype.None ? null : entry.Subtype.ToString(),
                    entry.Html,
                    entry.Rtf,
                    [.. entry.Files],
                    entry.IsPinned,
                    entry.Favorite,
                    entry.Note,
                    entry.UseCount,
                    [.. entry.Tags],
                    store.GroupOf(entry)?.Name)
                {
                    OcrText = entry.OcrText,
                    ImageWidth = entry.ImageWidth,
                    ImageHeight = entry.ImageHeight,
                    Expression = entry.Expression,
                    OriginalNumber = entry.TranslatedFrom is { } source ? exportedOriginals.GetValueOrDefault(source) : 0,
                });
                // Older clients can translate an unlinked saved expression. Keep
                // the resulting text, but never present it as a link to a plain source.
                if (entry is { Kind: EntryKind.Text, Expression: null, TranslatedFrom: null })
                    exportedOriginals[entry.Id] = dtos.Count;
            }

            done += page.Count;
            progress?.Report($"已收集 {done} 条");
        }

        WriteJson(zip, "entries.json", dtos);
        return (dtos.Count, imageNames.Count);
    }

    /// <summary>
    /// Reads an archive into the store. Overwrite replaces the history; merge
    /// keeps everything present and adds only what is missing, decided by
    /// content fingerprint — the same entry on two machines has two timestamps
    /// but one content.
    ///
    /// The import is all-or-nothing (O-03): the archive is unpacked and staged
    /// first, the database changes all land in one transaction, and the image
    /// originals only move in once that transaction has committed. A failure
    /// at any point leaves the library and the images directory untouched —
    /// an overwrite that stopped halfway used to be a cleared history with a
    /// message claiming nothing had been touched.
    /// </summary>
    public static BackupImportResult Import(
        string backupPath,
        EntryStore store,
        string imagesDirectory,
        bool overwrite,
        byte[]? passwordUtf16,
        IProgress<string>? progress = null)
    {
        try
        {
            var staged = Path.TrimEndingDirectorySeparator(imagesDirectory) + $".import-{Guid.NewGuid():N}";
            try
            {
                // Prepared whole before anything is written: by the time the
                // transaction starts, no unread byte of the archive can fail
                // it from the inside.
                ImportPlan plan;
                var (plain, isTemporary) = OpenPlainOrUnseal(backupPath, passwordUtf16);
                try
                {
                    plan = Prepare(plain, imagesDirectory, staged, overwrite, progress);
                }
                finally
                {
                    if (isTemporary) File.Delete(plain);
                }

                var outcome = Apply(store, plan, overwrite, progress);

                var (restored, missing) = CommitStagedImages(plan, imagesDirectory);
                return outcome with { ImagesRestored = restored, ImagesNotRestored = missing };
            }
            finally { DiscardStaging(staged); }
        }
        catch (Exception failure) when (DataLocation.IsFull(failure))
        {
            // expected: reading the encrypted spool or extracting originals failed before Apply.
            throw new BackupException("磁盘空间不足，导入未完成。请释放空间后重试。");
        }
        finally
        {
            if (passwordUtf16 is not null)
            {
                Array.Clear(passwordUtf16);
            }
        }
    }

    private static (string Path, bool Temporary) OpenPlainOrUnseal(string backupPath, byte[]? passwordUtf16)
    {
        using var probe = File.OpenRead(backupPath);
        var head = new byte[4];
        var read = probe.Read(head, 0, 4);

        // "PK\x03\x04" — an unencrypted archive is just the zip.
        if (read == 4 && head[0] == 'P' && head[1] == 'K')
        {
            return (backupPath, false);
        }

        probe.Seek(0, SeekOrigin.Begin);
        var magic = new byte[Magic.Length];
        try
        {
            probe.ReadExactly(magic);
        }
        catch (EndOfStreamException)
        {
            throw new BackupException("备份文件不完整。");
        }

        if (!magic.SequenceEqual(Magic))
        {
            // Known before the password is asked for: a file that is neither
            // a zip nor a sealed archive is not ours, whatever the password.
            throw new BackupException("这不是拾语的备份文件。");
        }

        if (passwordUtf16 is null)
        {
            throw new BackupException("这个备份加了口令，请输入口令后重试。");
        }

        try
        {
            var salt = new byte[16];
            probe.ReadExactly(salt);
            var iterations = BitConverter.ToInt32(ReadExactly(probe, 4));
            if (iterations is < 1 or > 10_000_000)
            {
                throw new BackupException("备份文件的加密参数不合法，可能已损坏。");
            }

            var plainPath = Path.GetTempFileName();
            try
            {
                using var output = File.Create(plainPath);
                using var aes = CreateArchiveCipher(passwordUtf16, salt, iterations);

                // Each chunk's ciphertext carries its own 16-byte tag after
                // the payload, so the buffer holds both.
                var chunk = new byte[ChunkSize + 16];
                while (true)
                {
                    var nonce = new byte[12];
                    var got = probe.Read(nonce, 0, 12);
                    if (got == 0)
                    {
                        break;
                    }

                    if (got < 12)
                    {
                        throw new BackupException("备份文件不完整。");
                    }

                    var loaded = ReadUpTo(probe, chunk, chunk.Length);
                    if (loaded <= 16)
                    {
                        throw new BackupException("备份文件不完整。");
                    }

                    try
                    {
                        var body = loaded - 16;
                        var plain = new byte[body];
                        aes.Decrypt(
                            nonce,
                            chunk.AsSpan(0, body),
                            chunk.AsSpan(body, 16),
                            plain);
                        output.Write(plain);
                    }
                    catch (CryptographicException)
                    {
                        throw new BackupException("口令不正确，或备份文件已损坏。");
                    }
                }

                return (plainPath, true);
            }
            catch
            {
                File.Delete(plainPath);
                throw;
            }
        }
        catch (EndOfStreamException)
        {
            throw new BackupException("备份文件不完整。");
        }
    }

    private sealed record ImportPlan(
        IReadOnlyList<GroupDto> Groups,
        IReadOnlyList<(Entry Entry, string? Group, int OriginalNumber)> Entries,
        IReadOnlyList<(string Staged, string Target)> Images,
        string? SettingsJson);

    /// <summary>
    /// Phase one, before anything is written: everything the import will need
    /// is read out of the archive and made ready. Malformed contents are
    /// refused here, so the write phase starts with no unread archive bytes
    /// left to fail on.
    /// </summary>
    private static ImportPlan Prepare(
        string zipPath, string imagesDirectory, string staged, bool overwrite, IProgress<string>? progress)
    {
        using var zip = ZipFile.OpenRead(zipPath);

        var manifest = zip.GetEntry("manifest.json") is { } manifestEntry
            ? ReadJson<ManifestDto>(manifestEntry)
            : null;
        if (manifest is null || manifest.Format != 1)
        {
            throw new BackupException("备份格式不认识——请用更新版本的拾语打开。");
        }

        // Overwrite promises both history and settings. Refuse a malformed
        // document before extracting images or entering the write transaction.
        // Merge intentionally ignores settings, including unreadable ones.
        var settings = overwrite ? ReadSettings(zip) : null;

        var groups = zip.GetEntry("groups.json") is { } groupsEntry
            ? ReadJson<List<GroupDto>>(groupsEntry) ?? []
            : [];

        var entriesEntry = zip.GetEntry("entries.json") ?? throw new BackupException("备份里没有条目数据，可能已损坏。");

        var stagedImages = new List<(string Staged, string Target)>();
        var entries = new List<(Entry Entry, string? Group, int OriginalNumber)>();
        try
        {
            Directory.CreateDirectory(staged);

            List<EntryDto> dtos;
            try
            {
                dtos = ReadJson<List<EntryDto>>(entriesEntry)
                    ?? throw new BackupException("备份里的条目列表损坏了，未导入。");
            }
            catch (JsonException)
            {
                throw new BackupException("备份里的条目数据损坏了，导入已取消，现有数据完好。");
            }

            if (dtos.Count != manifest.Entries)
                throw new BackupException("备份中的条数与清单不符，未导入。");

            foreach (var dto in dtos)
            {
                if (dto is not { Text: not null, Tags: not null, Files: not null })
                    throw new BackupException("备份里的条目数据不完整，未导入。");
                ValidateOriginal(dto, dtos, entries.Count);
                string? stagedPath = null;
                var target = (string?)null;
                if (dto.OriginalImage is { } carried)
                {
                    var name = Path.GetFileName(carried);
                    target = Path.Combine(imagesDirectory, name);
                    if (zip.GetEntry("images/" + name) is { } image)
                    {
                        stagedPath = Path.Combine(staged, name);
                        image.ExtractToFile(stagedPath, overwrite: true);
                    }
                }

                try
                {
                    entries.Add((AsEntry(dto, target), dto.Group, dto.OriginalNumber));
                }
                catch (Exception failure) when (
                    failure is FormatException or ArgumentException or ArgumentNullException
                    or ArgumentOutOfRangeException or InvalidOperationException)
                {
                    // expected: 已知形状的备份数据损坏——翻译成一句人话再抛。
                    throw new BackupException("备份里的条目数据损坏了，导入已取消，现有数据完好。");
                }

                if (stagedPath is not null && target is not null)
                {
                    stagedImages.Add((stagedPath, target));
                }
            }
        }
        catch (BackupException)
        {
            throw;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException && !DataLocation.IsFull(failure))
        {
            // expected: 图片解压的 IO 失败——同样收进人话。
            throw new BackupException("备份里的图片解不出来，导入已取消，现有数据完好。");
        }

        progress?.Report($"已读取 {entries.Count} 条");
        return new ImportPlan(groups, entries, stagedImages, settings);
    }

    // Check the archive's own relationships before opening a write transaction.
    // A valid unlinked snapshot survives deleting the original history row.
    private static void ValidateOriginal(EntryDto dto, List<EntryDto> rows, int preceding)
    {
        const string invalid = "备份中的双语表达或原文关联无效，未导入。";
        var pair = dto.Expression;
        if (pair is not null && ((EntryKind)dto.Kind != EntryKind.Text
            || string.IsNullOrWhiteSpace(pair.Original) || string.IsNullOrWhiteSpace(dto.Text)))
            throw new BackupException(invalid);

        if (dto.OriginalNumber == 0) return;
        if (dto.OriginalNumber < 0 || dto.OriginalNumber > preceding || (EntryKind)dto.Kind != EntryKind.Text)
            throw new BackupException(invalid);

        var source = rows[dto.OriginalNumber - 1];
        if ((EntryKind)source.Kind != EntryKind.Text || source.Expression is not null || source.OriginalNumber != 0
            || (pair is not null && (source.Text != pair.Original || pair.SourceApp != source.SourceApp)))
            throw new BackupException(invalid);
    }

    private static string? ReadSettings(ZipArchive zip)
    {
        const string refusal = "备份里的设置无法识别，未覆盖现有数据。若只需找回历史，请改选「合并导入」。";
        var entries = zip.Entries.Where(entry => entry.FullName == "settings.json").Take(2).ToArray();
        if (entries.Length == 0) return null;
        if (entries.Length != 1) throw new BackupException(refusal);
        try
        {
            using var stream = entries[0].Open();
            var json = SettingsDocument.ReadText(stream);
            if (json is null || SettingsDocument.Read(json) is null) throw new BackupException(refusal);
            return json;
        }
        catch (InvalidDataException)
        {
            throw new BackupException(refusal);
        }
    }

    /// <summary>
    /// Phase two: the whole write, in one transaction. A failure anywhere
    /// rolls everything back, and the error is reported as a
    /// <see cref="BackupException"/> so the UI can say the honest thing —
    /// that nothing was touched — and mean it.
    /// </summary>
    private static BackupImportResult Apply(
        EntryStore store, ImportPlan plan, bool overwrite, IProgress<string>? progress)
    {
        var outcome = new BackupImportResult(0, 0, 0, 0, plan.SettingsJson);

        try
        {
            store.RunInTransaction(() =>
            {
                if (overwrite)
                {
                    store.ClearAll();
                }

                // The groups land before the entries, in the order the archive
                // kept: CreateGroup appends, so their positions carry over
                // unchanged.
                var existingNames = new HashSet<string>(
                    store.Groups().Select(group => group.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var group in plan.Groups)
                {
                    if (existingNames.Add(group.Name))
                    {
                        var id = store.CreateGroup(group.Name, group.Icon);
                        if (group.Hidden)
                        {
                            store.SetGroupHidden(id, true);
                        }

                        outcome = outcome with { GroupsCreated = outcome.GroupsCreated + 1 };
                    }
                }

                var existing = new Dictionary<string, long>();
                if (!overwrite)
                {
                    // The fingerprints compare payloads too (a thumbnail is
                    // content), so the scan reads them — by id cursor, same as
                    // the export walk.
                    long afterId = 0;
                    while (true)
                    {
                        var page = store.EntriesWithBlobsAfter(afterId, 500);
                        if (page.Count == 0)
                        {
                            break;
                        }

                        foreach (var entry in page)
                        {
                            existing.TryAdd(ContentFingerprint.Of(entry), entry.Id);
                        }

                        afterId = page[^1].Id;
                    }
                }

                var added = 0;
                var skipped = 0;
                var localIds = new List<long>(plan.Entries.Count);
                foreach (var (entry, group, originalNumber) in plan.Entries)
                {
                    var fingerprint = overwrite ? null : ContentFingerprint.Of(entry);
                    if (fingerprint is not null && existing.TryGetValue(fingerprint, out var known))
                    {
                        localIds.Add(known);
                        skipped++;
                        continue;
                    }

                    var localId = store.ImportMappedEntry(entry, group, originalNumber == 0 ? null : localIds[originalNumber - 1]);
                    localIds.Add(localId);
                    if (fingerprint is not null) existing.Add(fingerprint, localId);
                    added++;

                    if (added % 200 == 0)
                    {
                        progress?.Report($"已导入 {added} 条");
                    }
                }

                outcome = outcome with { Added = added, SkippedExisting = skipped };
            });
        }
        catch (BackupException)
        {
            throw;
        }
        catch (Exception failure) when (DataLocation.IsFull(failure))
        {
            // expected: the library transaction has rolled back, and no image was moved.
            throw new BackupException("磁盘空间不足，本次导入已撤回。请释放空间后重试。");
        }
        catch (Exception failure) when (
            failure is Microsoft.Data.Sqlite.SqliteException
            or InvalidOperationException
            or IOException
            or UnauthorizedAccessException
            or KeyNotFoundException
            or ArgumentException)
        {
            // expected: 已知形状的中途失败——事务已保证全撤回，收进人话。
            throw new BackupException(
                "备份导入没能完成，已全部撤回——现有的历史和图片一点没动，可以换个备份再试。");
        }

        return outcome;
    }

    /// <summary>
    /// Phase three: the originals move in only after the transaction has
    /// committed. A target that already exists is left alone and the staged
    /// copy dropped — the entry's row was written pointing at the existing
    /// file, and overwriting it would be someone else's image under this
    /// entry's name. A failed move is reported separately: the rows have
    /// committed and a merge can retry missing originals without clearing them.
    /// </summary>
    private static (int Restored, int Missing) CommitStagedImages(ImportPlan plan, string imagesDirectory)
    {
        var restored = 0;
        var missing = 0;

        foreach (var (staged, target) in plan.Images.DistinctBy(image => image.Target, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(target))
                {
                    Directory.CreateDirectory(imagesDirectory);
                    File.Move(staged, target);
                    restored++;
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // expected: the file may have appeared between the check and move.
                if (!File.Exists(target)) missing++;
            }
        }

        return (restored, missing);
    }

    /// <summary>Removes the staging directory, if any of it is still there.</summary>
    private static void DiscardStaging(string staged)
    {
        try
        {
            if (Directory.Exists(staged))
            {
                Directory.Delete(staged, recursive: true);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // expected: 后面没人依赖暂存目录；删不掉的残余只是几个名字
            // 认得出的文件。
        }
    }

    /// <param name="originalTarget">
    /// Where the original belongs in this library's images directory — the
    /// staged copy moves there after the transaction commits. Null when the
    /// entry carries no original.
    /// </param>
    private static Entry AsEntry(EntryDto dto, string? originalTarget)
    {
        var image = (EntryKind)dto.Kind == EntryKind.Image;
        var sized = image && dto.ImageWidth > 0 && dto.ImageHeight > 0;
        return new Entry(0, dto.Text, dto.SourceApp, DateTimeOffset.FromUnixTimeMilliseconds(dto.CreatedAtMs))
        {
            Kind = (EntryKind)dto.Kind,
            ThumbnailPng = dto.Thumbnail is { } thumb ? Convert.FromBase64String(thumb) : null,
            OriginalPath = originalTarget,
            OcrText = image ? dto.OcrText : null,
            ImageWidth = sized ? dto.ImageWidth : 0,
            ImageHeight = sized ? dto.ImageHeight : 0,
            Expression = dto.Expression,
            IsPinned = dto.Pinned,
            Subtype = dto.Subtype is null ? EntrySubtype.None
                : Enum.TryParse<EntrySubtype>(dto.Subtype, out var parsed) ? parsed : EntrySubtype.None,
            Html = dto.Html,
            Rtf = dto.Rtf,
            Files = dto.Files,
            Favorite = dto.Favorite,
            Note = dto.Note,
            UseCount = dto.UseCount,
            Tags = dto.Tags,
        };
    }

    // SHIYUBK1 继续使用原始 UTF-16LE 字节与归档中记录的迭代次数，旧备份无需重写。
    private static AesGcm CreateArchiveCipher(byte[] passwordUtf16, byte[] salt, int iterations)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(passwordUtf16, salt, key, iterations, HashAlgorithmName.SHA256);
            return new AesGcm(key, 16);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void Seal(Stream plain, Stream output, byte[] passwordUtf16, IProgress<string>? progress)
    {
        var salt = RandomNumberGenerator.GetBytes(16);

        output.Write(Magic);
        output.Write(salt);
        output.Write(BitConverter.GetBytes(KdfIterations));
        progress?.Report("正在加密备份…");

        using var aes = CreateArchiveCipher(passwordUtf16, salt, KdfIterations);

        var buffer = new byte[ChunkSize];
        while (true)
        {
            var loaded = ReadUpTo(plain, buffer, ChunkSize);
            if (loaded == 0)
            {
                break;
            }

            var nonce = RandomNumberGenerator.GetBytes(12);
            output.Write(nonce);
            var sealedChunk = new byte[loaded + 16];
            aes.Encrypt(
                nonce,
                buffer.AsSpan(0, loaded),
                sealedChunk.AsSpan(0, loaded),
                sealedChunk.AsSpan(loaded, 16),
                associatedData: null);
            output.Write(sealedChunk);
        }
    }

    private static void WriteJson<T>(ZipArchive zip, string name, T value)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        JsonSerializer.Serialize(stream, value);
    }

    private static T? ReadJson<T>(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream);
    }

    private static byte[] ReadExactly(Stream stream, int count)
    {
        var buffer = new byte[count];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var got = stream.Read(buffer, total, count - total);
            if (got == 0)
            {
                break;
            }

            total += got;
        }

        return total;
    }
}
