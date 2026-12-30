namespace Shiyu.Core;

public sealed partial class EntryStore
{
    /// <summary>
    /// The shape the code expects. Bumped whenever a migration is added below.
    /// </summary>
    internal const int SchemaVersion = 18;

    /// <summary>
    /// What <see cref="EntrySubtype.None"/> is stored as. A value rather than
    /// NULL, so "classified, nothing specific" and "not yet classified" are
    /// different rows: the NULLs are exactly the ones an older build left
    /// behind, and once the migration has filled them, plain text is never
    /// rescanned on startup again (O-22).
    /// </summary>
    private const string SubtypeSentinel = "None";

    private void CreateSchema()
    {
        // WAL keeps readers from blocking the writer and leaves the database
        // consistent if the process is killed — the history must survive that.
        Execute("PRAGMA journal_mode = WAL;");

        // Off by default in SQLite, and without it the cascade that removes an
        // entry's tags when the entry goes would silently not happen.
        Execute("PRAGMA foreign_keys = ON;");
        Execute("""
            CREATE TABLE IF NOT EXISTS entries (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                text        TEXT    NOT NULL,
                source_app  TEXT    NULL,
                created_at  INTEGER NOT NULL
            );
            """);
        Execute("CREATE INDEX IF NOT EXISTS idx_entries_created_at ON entries (created_at DESC);");

        Migrate();
    }

    /// <summary>
    /// Brings an older database up to date in place.
    ///
    /// The history is the point of this application, so migrations only ever
    /// add: a user who upgrades must find everything they had, not an empty
    /// list and no explanation.
    /// </summary>
    private void Migrate()
    {
        var from = ReadSchemaVersion();

        if (from < 2)
        {
            // Text entries predate images, so they default to kind 0 and carry
            // no thumbnail or original — exactly what an existing row means.
            Execute("ALTER TABLE entries ADD COLUMN kind INTEGER NOT NULL DEFAULT 0;");
            Execute("ALTER TABLE entries ADD COLUMN thumbnail BLOB NULL;");
            Execute("ALTER TABLE entries ADD COLUMN original_path TEXT NULL;");
        }

        if (from < 3)
        {
            Execute("ALTER TABLE entries ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;");

            // Tags are their own rows rather than a comma-separated column, so
            // renaming one is a single update and filtering by one is an index
            // lookup instead of a scan with string matching.
            Execute("""
                CREATE TABLE IF NOT EXISTS tags (
                    id   INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL COLLATE NOCASE UNIQUE
                );
                """);
            Execute("""
                CREATE TABLE IF NOT EXISTS entry_tags (
                    entry_id INTEGER NOT NULL REFERENCES entries(id) ON DELETE CASCADE,
                    tag_id   INTEGER NOT NULL REFERENCES tags(id)    ON DELETE CASCADE,
                    PRIMARY KEY (entry_id, tag_id)
                );
                """);
            Execute("CREATE INDEX IF NOT EXISTS idx_entry_tags_tag ON entry_tags (tag_id);");
        }

        if (from < 4)
        {
            // One row per source application: its icon, or a tombstone saying
            // none was found. A thousand entries share one cached copy, and an
            // uninstalled application keeps showing what was extracted while
            // it was still alive.
            Execute("""
                CREATE TABLE IF NOT EXISTS applications (
                    name TEXT PRIMARY KEY,
                    icon BLOB NULL
                );
                """);
        }

        if (from < 5)
        {
            // What a text entry is — link, email, colour, path — recorded at
            // write time so lists and filters never re-derive it per row.
            Execute("ALTER TABLE entries ADD COLUMN sub_type TEXT NULL;");
        }

        if (from < 6)
        {
            // The formatted forms of a rich copy, kept for pasting back with
            // formatting. Existing rows have none, and stay as they are.
            Execute("ALTER TABLE entries ADD COLUMN html TEXT NULL;");
            Execute("ALTER TABLE entries ADD COLUMN rtf TEXT NULL;");
        }

        if (from < 7)
        {
            // A file copy's paths, newline-joined and capped. Existing rows
            // have none, and stay as they are.
            Execute("ALTER TABLE entries ADD COLUMN files TEXT NULL;");
        }

        if (from < 8)
        {
            // Organisation, not content: a favourite belongs to a collection
            // without moving; a note is the entry's public face; a use count
            // remembers how often the entry came back.
            Execute("ALTER TABLE entries ADD COLUMN favorite INTEGER NOT NULL DEFAULT 0;");
            Execute("ALTER TABLE entries ADD COLUMN note TEXT NULL;");
            Execute("ALTER TABLE entries ADD COLUMN use_count INTEGER NOT NULL DEFAULT 0;");
        }

        if (from < 9)
        {
            // Groups are vertical containment — "this entry belongs to that
            // pile" — as against tags, which are horizontal labels for
            // filtering. Deleting a group orphans nothing: the foreign key
            // nulls the column and the entry simply returns to ungrouped.
            Execute("""
                CREATE TABLE IF NOT EXISTS groups (
                    id       INTEGER PRIMARY KEY AUTOINCREMENT,
                    name     TEXT    NOT NULL,
                    icon     TEXT    NULL,
                    position INTEGER NOT NULL DEFAULT 0,
                    hidden   INTEGER NOT NULL DEFAULT 0
                );
                """);
            Execute("ALTER TABLE entries ADD COLUMN group_id INTEGER NULL REFERENCES groups(id) ON DELETE SET NULL;");
            Execute("CREATE INDEX IF NOT EXISTS idx_entries_group ON entries (group_id);");
        }

        if (from < 10)
        {
            // A translation the user chose to keep, linked to the entry it
            // came from. The link is a reference, not a leash: delete the
            // original and the translation stays, merely unlinked.
            Execute("ALTER TABLE entries ADD COLUMN translated_from INTEGER NULL REFERENCES entries(id) ON DELETE SET NULL;");
        }

        if (from < 11)
        {
            // The original image's pixel size, so the preview panel can pick
            // its final size from the database without loading a thing. Rows
            // that predate the column get theirs read back out of the
            // thumbnail header — same aspect, and it is already in the row.
            Execute("ALTER TABLE entries ADD COLUMN image_width INTEGER NOT NULL DEFAULT 0;");
            Execute("ALTER TABLE entries ADD COLUMN image_height INTEGER NOT NULL DEFAULT 0;");
            BackfillImageSizes();
        }

        if (from < 12)
        {
            // Every list path — Recent, Page, Find, Search — orders by this
            // exact triple. Without the index each of those is a full scan
            // plus a sort; with it, a page is an index walk that stops at the
            // limit (O-22). It lives here rather than in CreateSchema because
            // the last column of the triple only exists from version 9 on.
            Execute("""
                CREATE INDEX IF NOT EXISTS idx_entries_order
                ON entries (pinned DESC, created_at DESC, id DESC);
                """);

            // One-time version of the subtype backfill that used to run on
            // every open. Rows written since subtypes existed store a value at
            // write time — 'None' when there is nothing more specific — so the
            // only rows with a NULL are ones an older build left behind. This
            // pass classifies those and stamps the rest, after which NULL never
            // recurs and the every-startup rescan is gone (O-22).
            BackfillSubtypesOnce();
        }

        if (from < 13)
        {
            // The wide payloads — thumbnails, HTML, RTF — leave the entries
            // table for a side table keyed by the same id. In the old layout
            // they sat before pinned and note in every record, so listing a
            // page walked each row's overflow pages even though the list
            // never wanted the payloads (O-22).
            SplitBlobsIntoSideTable();
        }

        if (from < 14)
        {
            // The trigram full-text index that finally makes Chinese search
            // indexable (O-22): the default tokeniser refuses to segment
            // Chinese, which is why search was a LIKE scan for so long. A
            // trigram index keeps substring semantics — every three-character
            // window of the text is a token — so 剪贴板 finds 剪贴板历史
            // exactly as LIKE did, without walking the table.
            CreateFullTextIndex();
        }

        if (from < 15)
        {
            // 翻译记录（用户需求 2026-10-09）：翻译框与反向输入框的每次翻译一行，与剪贴板
            // 条目分开——它们不进窄条，按自己的周期清空，删掉也不碰任何条目。
            Execute("""
                CREATE TABLE IF NOT EXISTS translation_log (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    original    TEXT    NOT NULL,
                    translated  TEXT    NOT NULL,
                    origin      TEXT    NOT NULL,
                    template    TEXT    NOT NULL,
                    created_at  INTEGER NOT NULL
                );
                """);
            Execute("CREATE INDEX IF NOT EXISTS idx_translation_log_created_at ON translation_log (created_at DESC);");
        }

        // 生词本（评审 2026-10-16 F-09）：翻译记录多一列，存收进生词本时那张词典卡的要点（JSON）。按列在不在判断，
        // 不按版本号：旧版拾语打开过新库会把 user_version 改回去，再回到新版时不能因为"列已存在"起不来。
        if (from < 16 && !HasColumn("vocabulary", "translation_log"))
        {
            Execute("ALTER TABLE translation_log ADD COLUMN vocabulary TEXT NULL;");
        }

        // 图里的字（评审 2026-10-16 F-07）：条目多一列 ocr_text（NULL = 还没认过，空串 = 认过、没有字），全文索引
        // 加这一列，复制过的截图搜其中的词也能搜到。同样按列在不在判断。
        if (from < 17)
        {
            WidenFullTextIndex();
        }

        // translated_from 指向原条目、删原条目时置空（ON DELETE SET NULL）：没有索引时，每删一行 SQLite 都要扫一遍
        // 全表找指向它的行——两万条的库按保留期清掉一万七千条要一分多钟（QA F-03，2026-10-23）。不看版本号：
        // 旧版打开过的库也该有，IF NOT EXISTS 让它只建一次。
        Execute("CREATE INDEX IF NOT EXISTS idx_entries_translated_from ON entries (translated_from);");

        // A saved pair is metadata on its translation, not a second history.
        // Never infer consent from old translations, favorites or log entries.
        // Each step also tolerates a previous version resetting user_version.
        if (from < 18)
        {
            if (!HasColumn("expression_original")) Execute("ALTER TABLE entries ADD COLUMN expression_original TEXT NULL;");
            if (!HasColumn("expression_app")) Execute("ALTER TABLE entries ADD COLUMN expression_app TEXT NULL;");
            if (!HasColumn("expression_term")) Execute("ALTER TABLE entries ADD COLUMN expression_term INTEGER NOT NULL DEFAULT 0;");
            Execute("""
                CREATE INDEX IF NOT EXISTS idx_entries_expression ON entries (pinned DESC, created_at DESC, id DESC)
                WHERE expression_original IS NOT NULL;
                """);
        }

        // MostRecent() orders by created_at DESC, id DESC alone — pinned is not
        // part of the duplicate check. No index starts with created_at and
        // carries id: idx_entries_created_at is single-column and
        // idx_entries_order leads with pinned, so SQLite walked the whole table
        // and sorted it to return one row (51 ms on 100k entries, 259 ms on
        // 500k — synchronously on every clipboard copy, because
        // ClipboardPipeline asks MostRecent() before deciding repeat vs append).
        // This composite index serves the ordering directly and stops at the
        // first row. Created regardless of the stamped version, like
        // idx_entries_translated_from: a library a 0.18.6 build already
        // stamped 18 still gets it on the next open, and IF NOT EXISTS keeps
        // that one-time.
        Execute("CREATE INDEX IF NOT EXISTS idx_entries_recent ON entries (created_at DESC, id DESC);");

        // The same ordering for the translation log: LogTranslation() first
        // asks for the newest row (created_at DESC, id DESC LIMIT 1) to
        // collapse an identical repeat, and translation_log only carried the
        // single-column created_at index — a full scan plus sort on every
        // translation (about 20–28 ms at 100k rows). The unfiltered list page
        // reads in the same order and shares the index too. The table is
        // created above when arriving from before version 15; for any
        // readable library it exists by this point.
        Execute("CREATE INDEX IF NOT EXISTS idx_translation_log_recent ON translation_log (created_at DESC, id DESC);");

        // 10WH 筛选/查词索引（见 docs/10wh/filter-indexes.md）：都是纯增量、幂等、不抬 SchemaVersion 的索引，
        // 在 Migrate() 末尾无条件建，所以 v1–v18 的旧库、被 0.18.6 标成 18 的库和全新库都会补建；已建过的库
        // 再开是 no-op（UpgradeFixtureTests 的二次启动断言 schema_version 不变）。列顺序让 WHERE 前缀列在前、
        // Find/CountMatching 的 ORDER BY pinned DESC, created_at DESC, id DESC 在后，计划器可顺序取前 N 行。

        // 窄条/历史「只看收藏」：favorite 没有索引时 Find(Favorite=true) 要把 idx_entries_order 全扫一遍
        // （100k 条 27 ms），CountMatching(Favorite=true) 全表 COUNT（12 ms）。部分索引只装收藏行，
        // WHERE favorite = 1 与 BuildFilterConditions 里的条件逐字一致，计划器能证明蕴含。
        Execute("""
            CREATE INDEX IF NOT EXISTS idx_entries_favorite
            ON entries (pinned DESC, created_at DESC, id DESC)
            WHERE favorite = 1;
            """);

        // 子类型筛选（链接/邮箱/颜色/路径）：以前同样全扫 idx_entries_order（Find 28 ms、Count 12–15 ms）。
        // 前缀 sub_type 定位，后续三列直接按列表顺序排；路径筛选的 IN ('LocalPath','UncPath') 会在命中
        // 行上再用 TEMP B-TREE 合并（命中集大时只排这一小撮，见报告）。
        Execute("""
            CREATE INDEX IF NOT EXISTS idx_entries_subtype
            ON entries (sub_type, pinned DESC, created_at DESC, id DESC);
            """);

        // 类型筛选（文本/图片/文件）：Find(Kind) 之前靠 idx_entries_order 扫到够数为好，但 CountMatching(Kind)
        // 每次筛选/重载都全表 COUNT（11–12 ms）；文件筛选无命中时 Find 还要扫完整表（27 ms）。前缀 kind
        // 既让 Count 走覆盖索引（图片 0.2 ms、文件 0.006 ms、文本 1.5 ms），也让 Find 直接按序取前 N 行。
        // 另：ImagesCreatedBetween/ImagesAwaitingText/ImagesWithOriginalsBefore 也因前缀 kind 受益（见报告）。
        Execute("""
            CREATE INDEX IF NOT EXISTS idx_entries_kind
            ON entries (kind, pinned DESC, created_at DESC, id DESC);
            """);

        // 图片维护扫描（ImagesCreatedBetween / ImagesAwaitingText / ImagesWithOriginalsBefore）按 kind=1
        // 加时间范围或按时间取最新 N 条：只有 idx_entries_kind（中间夹着 pinned）时计划器会选它再做
        // 全量排序——100k 库里取 200 张待认图从 0.35 ms 变成 11.6 ms，保留清扫按批取 200 张从 0.36 ms
        // 变成 20 ms。补一条 (kind, created_at DESC, id DESC)：图片范围与待认图走创建时间索引、不再排序；
        // 同时 TranslationHistory/ExpressionBook 的 kind = 0 文本查找也不再排序（命中 20 ms → 0.02 ms）。
        Execute("""
            CREATE INDEX IF NOT EXISTS idx_entries_kind_created
            ON entries (kind, created_at DESC, id DESC);
            """);

        // 翻译记录：LatestTranslationId(original)（词典卡点星/收词）按 original 等值 + 时间/编号倒序取第一条，
        // 没有索引时全表扫 + 排序（100k 行 22 ms）。原表只有单列 created_at 索引。
        Execute("""
            CREATE INDEX IF NOT EXISTS idx_translation_log_original
            ON translation_log (original, created_at DESC, id DESC);
            """);

        // 生词本相关查询（InVocabulary 每次开单词卡、RemoveFromVocabulary 取消星标、CountTranslationLog/
        // TranslationLog(vocabularyOnly)、PlanLogExport(vocabularyOnly)）都只关心 vocabulary IS NOT NULL 的行。
        // 用只覆盖非空行的部分索引（按列表顺序排）：不引入表达式索引/生成列，也不改 JSON 解析语义
        // （json_extract 对 JSON5/坏 JSON 的行为保持原样）；计划器对 vocabulary IS NOT NULL 直接走这个
        // 小索引（100k 行里 200 行生词），Count 0.01 ms、InVocabulary/RemoveFromVocabulary 0.1 ms 级。
        // 注意：靠 vocabulary 列存在的迁移（from < 16）在本行之前跑完；旧库（v15）会先补列再建此索引。
        Execute("""
            CREATE INDEX IF NOT EXISTS idx_translation_log_vocab
            ON translation_log (created_at DESC, id DESC)
            WHERE vocabulary IS NOT NULL;
            """);

        // 10WH 字段搜索索引（见 docs/10wh/field-search-fts.md）：备注单独一张 trigram 全文索引，
        // 来源应用普通索引 + 小名表，3 个字符以上的关键词不再为了 note LIKE / source_app LIKE
        // 对 entries 全表扫描（10 万条 Find 20 ms / Count 19 ms → 0.2–0.3 ms）。
        // 不抬 SchemaVersion：无条件 IF NOT EXISTS 建在 Migrate() 末尾，v1–v18 的旧库、被 0.18.6
        // 标成 18 的库和全新库都会补建；旧版 0.18.6 打开新库时触发器仍在库内，旧版写入会自动同步。
        CreateFieldSearchIndex();

        if (from != SchemaVersion)
        {
            Execute($"PRAGMA user_version = {SchemaVersion};");
        }
    }

    /// <summary>
    /// 字段搜索的索引与触发器（10WH）：<c>entries_field_fts</c> 只索引 <c>note</c>（外部内容表
    /// <c>entries</c>，trigram 分词），<c>source_app</c> 不建 FTS——一张 <c>entry_source_names</c>
    /// 小名表装 DISTINCT 来源名（量级几十行），查询时 <c>source_app IN (SELECT name … LIKE …)</c>
    /// 走普通索引 <c>idx_entries_source_app</c>。
    ///
    /// 为什么 note 单独建：普通复制（note 为空）不写 FTS，<c>Append</c> 几乎零写放大；触发器带
    /// <c>WHEN new.note IS NOT NULL</c>，只有备注实际有值时才进索引。<c>source_app</c> 从不 UPDATE，
    /// 名表只需要 INSERT 触发器（只增不减，保留旧名无害）。
    ///
    /// 幂等：DDL、首次回填和“已回填”标记在同一个事务里，中断就整体回滚、下次打开自动重来。
    /// 已回填的库再次打开只跑几条 no-op 的 IF NOT EXISTS（~0.06 ms）和一次标记查询（~0.005 ms），
    /// 不 rebuild、不改 <c>schema_version</c>。
    /// </summary>
    private void CreateFieldSearchIndex()
    {
        using var transaction = _connection.BeginTransaction();

        long Scalar(string sql)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        void Exec(string sql)
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // 表在就说明不是第一次建；万一索引表被手工删过，表不在就无条件重灌。
        var fresh = Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'entries_field_fts';") == 0;

        Exec("""
            CREATE TABLE IF NOT EXISTS entry_source_names (
                name TEXT PRIMARY KEY
            ) WITHOUT ROWID;
            """);
        Exec("CREATE INDEX IF NOT EXISTS idx_entries_source_app ON entries (source_app);");
        Exec("""
            CREATE VIRTUAL TABLE IF NOT EXISTS entries_field_fts USING fts5(
                note,
                tokenize = 'trigram',
                content = 'entries',
                content_rowid = 'id');
            """);
        Exec("""
            CREATE TRIGGER IF NOT EXISTS entries_field_fts_insert AFTER INSERT ON entries
            WHEN new.note IS NOT NULL BEGIN
                INSERT INTO entries_field_fts (rowid, note) VALUES (new.id, new.note);
            END;
            """);
        Exec("""
            CREATE TRIGGER IF NOT EXISTS entries_field_fts_delete AFTER DELETE ON entries
            WHEN old.note IS NOT NULL BEGIN
                INSERT INTO entries_field_fts (entries_field_fts, rowid, note)
                VALUES ('delete', old.id, old.note);
            END;
            """);
        Exec("""
            CREATE TRIGGER IF NOT EXISTS entries_field_fts_update AFTER UPDATE OF note ON entries
            WHEN old.note IS NOT new.note BEGIN
                INSERT INTO entries_field_fts (entries_field_fts, rowid, note)
                SELECT 'delete', old.id, old.note WHERE old.note IS NOT NULL;
                INSERT INTO entries_field_fts (rowid, note)
                SELECT new.id, new.note WHERE new.note IS NOT NULL;
            END;
            """);
        Exec("""
            CREATE TRIGGER IF NOT EXISTS entry_source_names_insert AFTER INSERT ON entries
            WHEN new.source_app IS NOT NULL
             AND NOT EXISTS (SELECT 1 FROM entry_source_names WHERE name = new.source_app) BEGIN
                INSERT OR IGNORE INTO entry_source_names (name) VALUES (new.source_app);
            END;
            """);
        Exec("CREATE TABLE IF NOT EXISTS entry_search_state (id INTEGER PRIMARY KEY CHECK (id = 1));");

        var built = Scalar("SELECT COUNT(*) FROM entry_search_state WHERE id = 1;") == 1;
        if (!fresh && built)
        {
            transaction.Commit();
            return;
        }

        // 首次回填（或索引表被删后重建）：名表从现有 source_app 补齐；note 索引是稀疏的（只装
        // 非空备注），先 delete-all 清空再按 id 灌入，空备注的行不占索引。与触发器语义一致：
        // 只有 note IS NOT NULL 的行在 entries_field_fts_docsize 里。
        Exec("INSERT OR IGNORE INTO entry_source_names (name) SELECT DISTINCT source_app FROM entries WHERE source_app IS NOT NULL;");
        Exec("INSERT INTO entries_field_fts (entries_field_fts) VALUES ('delete-all');");
        Exec("INSERT INTO entries_field_fts (rowid, note) SELECT id, note FROM entries WHERE note IS NOT NULL;");
        Exec("INSERT OR IGNORE INTO entry_search_state (id) VALUES (1);");
        transaction.Commit();
    }

    /// <summary>
    /// Fills <c>image_width</c>/<c>image_height</c> for image rows that have
    /// neither, from the thumbnail's IHDR chunk. Idempotent by the WHERE
    /// clause, so a database that arrives half-backfilled finishes the job on
    /// the next open.
    /// </summary>
    private void BackfillImageSizes()
    {
        using var read = _connection.CreateCommand();
        read.CommandText = "SELECT id, thumbnail FROM entries WHERE kind = 1 AND image_width = 0;";
        var pending = new List<(long Id, int Width, int Height)>();

        using (read)
        {
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetValue(1) is byte[] { Length: > 0 } png
                    && PngSize.Read(png) is { } size)
                {
                    pending.Add((reader.GetInt64(0), size.Width, size.Height));
                }
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        using var write = _connection.CreateCommand();
        write.CommandText = """
            UPDATE entries SET image_width = $w, image_height = $h WHERE id = $id;
            """;
        var id = write.CreateParameter();
        id.ParameterName = "$id";
        var width = write.CreateParameter();
        width.ParameterName = "$w";
        var height = write.CreateParameter();
        height.ParameterName = "$h";
        write.Parameters.AddRange([id, width, height]);

        foreach (var (rowId, w, h) in pending)
        {
            id.Value = rowId;
            width.Value = w;
            height.Value = h;
            write.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Classifies any rows recorded before subtypes existed, and stamps the
    /// rest with the 'None' sentinel — see <see cref="SubtypeSentinel"/>.
    ///
    /// Runs once, from the migration that owns it, not on every open: the
    /// every-open version re-selected all plain text forever because plain
    /// text was stored as NULL and NULL was exactly what it looked for.
    /// Interrupted mid-run it simply runs again — version 12 is only stamped
    /// after the last row is non-NULL — so a killed upgrade finishes itself on
    /// the next open.
    /// </summary>
    private void BackfillSubtypesOnce()
    {
        var updates = new List<(long id, string subtype)>();

        // The reader is fully closed before any write: SQLite allows one
        // statement at a time per connection, and a cursor held open across
        // the update turns a routine backfill into a lock error.
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = "SELECT id, text FROM entries WHERE sub_type IS NULL AND kind = 0;";

            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                updates.Add((reader.GetInt64(0), SubtypeClassifier.Detect(reader.GetString(1)).ToString()));
            }
        }

        if (updates.Count == 0)
        {
            return;
        }

        using var transaction = _connection.BeginTransaction();

        using var update = _connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE entries SET sub_type = $subtype WHERE id = $id;";
        var subtypeParameter = update.CreateParameter();
        subtypeParameter.ParameterName = "$subtype";
        update.Parameters.Add(subtypeParameter);
        var idParameter = update.CreateParameter();
        idParameter.ParameterName = "$id";
        update.Parameters.Add(idParameter);

        foreach (var (id, subtype) in updates)
        {
            subtypeParameter.Value = subtype;
            idParameter.Value = id;
            update.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>
    /// Copies thumbnail/html/rtf from the entries table into
    /// <c>entry_blobs</c>, then drops the old columns.
    ///
    /// The copy runs in batches, each its own transaction, so an upgrade of a
    /// large history never holds one unbounded transaction open. Both
    /// statements of a batch are keyed on "has a payload AND already has a
    /// side-table row", which makes the whole pass idempotent: interrupted at
    /// any point, the next open simply continues with the rows that still
    /// carry payloads — version 13 is stamped only after the last one moved.
    ///
    /// The copy is pure SQL (INSERT…SELECT) rather than read-into-memory:
    /// a batch of five hundred rich entries can be half a gigabyte, and the
    /// per-batch payload never needs to exist in the process at all.
    /// </summary>
    private void SplitBlobsIntoSideTable()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS entry_blobs (
                entry_id  INTEGER PRIMARY KEY REFERENCES entries(id) ON DELETE CASCADE,
                thumbnail BLOB NULL,
                html      TEXT NULL,
                rtf       TEXT NULL
            );
            """);

        // A database arriving here through the version ladder always has the
        // three columns — version 2 added them long before this step runs. The
        // guard is for the one shape that can arrive without them: a database
        // whose version was set back by hand (tests simulate old versions that
        // way), where there is simply nothing to move.
        if (!HasColumn("thumbnail"))
        {
            return;
        }

        const int batch = 500;

        while (true)
        {
            using var write = _connection.BeginTransaction();

            long copied;
            using (var copy = _connection.CreateCommand())
            {
                copy.Transaction = write;
                copy.CommandText = $"""
                    INSERT INTO entry_blobs (entry_id, thumbnail, html, rtf)
                    SELECT id, thumbnail, html, rtf FROM entries
                    WHERE (thumbnail IS NOT NULL OR html IS NOT NULL OR rtf IS NOT NULL)
                      AND NOT EXISTS (SELECT 1 FROM entry_blobs b WHERE b.entry_id = entries.id)
                    LIMIT {batch}
                    RETURNING entry_id;
                    """;
                using var reader = copy.ExecuteReader();
                copied = 0;
                while (reader.Read())
                {
                    copied++;
                }
            }

            using (var clear = _connection.CreateCommand())
            {
                clear.Transaction = write;
                clear.CommandText = """
                    UPDATE entries SET thumbnail = NULL, html = NULL, rtf = NULL
                    WHERE (thumbnail IS NOT NULL OR html IS NOT NULL OR rtf IS NOT NULL)
                      AND EXISTS (SELECT 1 FROM entry_blobs b WHERE b.entry_id = entries.id);
                    """;
                clear.ExecuteNonQuery();
            }

            write.Commit();

            if (copied < batch)
            {
                break;
            }
        }

        // Drop rather than abandon: a column left in the schema would keep
        // collecting writes. DROP COLUMN hides the column but leaves its bytes
        // in the file, so old rows would still pay the overflow-page walk —
        // VACUUM rewrites every row through the new schema, which is what
        // turns "narrow rows" from an aspiration into a property of the file.
        // It runs once, here, outside any transaction, as VACUUM requires.
        Execute("ALTER TABLE entries DROP COLUMN thumbnail;");
        Execute("ALTER TABLE entries DROP COLUMN html;");
        Execute("ALTER TABLE entries DROP COLUMN rtf;");
        Execute("VACUUM;");
    }

    /// <summary>
    /// The trigram full-text index over the entries' text, and the triggers
    /// that keep it in step with every write path — including the ones inside
    /// an import transaction, which is exactly why sync lives in triggers
    /// rather than at call sites: a rollback rolls the index back with the
    /// rows, and no future write path can forget it.
    ///
    /// External content (<c>content='entries'</c>): the text is stored once,
    /// in the table that owns it; the index holds only the trigrams. The
    /// 'delete' commands in the triggers hand FTS the old text because with
    /// external content it cannot re-read what is already gone.
    ///
    /// The rebuild command repopulates from the content table in one atomic
    /// statement, so a database that arrives mid-upgrade either has the whole
    /// index or none of it, and the migration simply runs again.
    /// </summary>
    private void CreateFullTextIndex()
    {
        // 索引里有图里认出来的字（评审 2026-10-16 F-07），外部内容表按列名回 entries 取，列得先在。
        if (!HasColumn("ocr_text"))
        {
            Execute("ALTER TABLE entries ADD COLUMN ocr_text TEXT NULL;");
        }

        Execute("""
            CREATE VIRTUAL TABLE IF NOT EXISTS entries_fts USING fts5(
                text,
                ocr_text,
                tokenize = 'trigram',
                content = 'entries',
                content_rowid = 'id');
            """);

        Execute("""
            CREATE TRIGGER IF NOT EXISTS entries_fts_insert AFTER INSERT ON entries BEGIN
                INSERT INTO entries_fts (rowid, text, ocr_text) VALUES (new.id, new.text, new.ocr_text);
            END;
            """);
        Execute("""
            CREATE TRIGGER IF NOT EXISTS entries_fts_delete AFTER DELETE ON entries BEGIN
                INSERT INTO entries_fts (entries_fts, rowid, text, ocr_text) VALUES ('delete', old.id, old.text, old.ocr_text);
            END;
            """);
        Execute("""
            CREATE TRIGGER IF NOT EXISTS entries_fts_update AFTER UPDATE OF text, ocr_text ON entries BEGIN
                INSERT INTO entries_fts (entries_fts, rowid, text, ocr_text) VALUES ('delete', old.id, old.text, old.ocr_text);
                INSERT INTO entries_fts (rowid, text, ocr_text) VALUES (new.id, new.text, new.ocr_text);
            END;
            """);

        Execute("INSERT INTO entries_fts (entries_fts) VALUES ('rebuild');");
    }

    /// <summary>
    /// 全文索引从一列（text）换成两列（text、ocr_text）（评审 2026-10-16 F-07）：拆掉旧的表与三个触发器、照新样子
    /// 重建、整表重灌。已经是两列的（旧版改回过版本号的库）不动——按索引里有没有那一列判断，不按版本号。
    /// </summary>
    private void WidenFullTextIndex()
    {
        if (HasColumn("ocr_text", "entries_fts"))
        {
            return;
        }

        Execute("DROP TRIGGER IF EXISTS entries_fts_insert;");
        Execute("DROP TRIGGER IF EXISTS entries_fts_delete;");
        Execute("DROP TRIGGER IF EXISTS entries_fts_update;");
        Execute("DROP TABLE IF EXISTS entries_fts;");
        CreateFullTextIndex();
    }

    private int ReadSchemaVersion()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar());

        // A database created before versioning began still has the original
        // three columns and reports zero; treat it as version 1.
        return version == 0 && HasColumn("kind") ? 2 : Math.Max(version, 1);
    }

    private bool HasColumn(string name, string table = "entries")
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $name;";
        command.Parameters.AddWithValue("$table", table);
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
