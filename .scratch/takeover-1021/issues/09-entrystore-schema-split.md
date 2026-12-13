# 09 — EntryStore 的建表与迁移拆成独立的 partial 文件

**来源：** 接手摸底（`EntryStore.cs` 1765 行，其中约 500 行是 schema v17 的建表与逐版迁移）
**Status:** done（2026-12-13，纯源码拆分，两项工程验收见文末）

**What to build:** `EntryStore` 已经是 partial（`EntryTags` / `EntryGroups` / `EntryBackup` / `TranslationLog`…各一个文件），
把 `CreateSchema` / `Migrate` / `ReadSchemaVersion` 及其常量搬进 `EntryStoreSchema.cs`。**只搬家，SQL 一个字不改。**

**验收：**
- [x] 迁移相关测试（`SchemaMigrationTests`、`ImageSizeMigrationTests`、`StorageScaleTests`、`SubtypeStoreTests`、`OcrStorageTests`、`VocabularyTests`）与全量 Core 全绿。
- [x] `git diff --color-moved` 显示迁移代码是整块搬动。

## Comments

- 迁移路径有逐版本测试守着（v2、v10–v16 都有用例），拆的风险低；测试矩阵 G-11（升级黄金 fixture）仍 open，可顺手补。
- 2026-12-13：基于工作区 v18（含未提交的表达迁移与打开保护）拆分，未拿 HEAD 的 v17 覆盖。迁移常量、`CreateSchema` 至 `HasColumn`、只在迁移里调用的 `Execute` 移到 `EntryStoreSchema.cs`，连接、查询列、标签分隔符与运行期读写留在原文件。使用隔离前后目录执行 `git diff --no-index --color-moved=plain`，移出与移入均标出 559 行；按原位重组和原文件 78,223 字节完全相同。未改 SQL 或版本戳。
- 拆分前后 6 组各 57 项，按 TRX 名称逐项匹配；新增历史样本 41 项。最终 Release Core 2539、Windows 59 全通过。[验证范围与边界](../../experience-1212/stability.md)另列，不代签安装器升级。
