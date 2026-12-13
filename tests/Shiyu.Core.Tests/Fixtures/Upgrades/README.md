# 历史升级样本

这里的样本只含固定合成数据。`UpgradeFixtureTests` 将旧库解压到每例独占的临时目录，通过 `LibraryStartup` 打开两次。普通单测不依赖完整 Git 历史，也不会调用安装器、读本机设置或连接服务商。

- `schema-01` 到 `schema-17` 来自第一个写出相应结构的 Core 提交。第一版还没有版本戳，`user_version` 为 0；16 是未单独发版的中间结构。每份文件是 SQLite 主文件经 gzip、Base64 编码的文本。生成前已关闭写入连接并释放连接池；未用当前库删列或改版本号模拟旧库。
- `settings-map.json` 覆盖 v0.9.0 至 v0.18.5 的 23 个正式标签，不含 rc。每个标签都运行自己的 `AppSettings.Save`。完全相同的输出共用一份 JSON；不启用真实服务、密钥或系统热键。
- v0.9.0、v0.10.0、v0.13.0 另在各自 JSON 的临时副本内填入固定假标记，核对单槽、独立来源和多服务商三种布局的归属、保存和重载。只用 `.invalid` 虚构域名与内存保护替身，不改原始样本。
- `settings-current.delta.json` 是手工审查的未发布增量，以最后一个正式版本的样本为底。仅用来测试设置序列化，不把其中的虚构位置当作运行路径。测试检查当前可写字段集合、值、重新读取，以及不同历史版本的缺省值和显式偏好。

## 复现
在仓库根目录用 .NET 10 SDK 执行。常规回归只需第一条；后两条需本地有生成脚本固定的完整 Git 对象和项目 NuGet 依赖缓存。

```powershell
dotnet test tests/Shiyu.Core.Tests -c Release --filter FullyQualifiedName~UpgradeFixtureTests
dotnet run --file tools/checks/generate-upgrades.cs -- --check
dotnet run --file tools/checks/verify-library.cs
```

`--check` 用 `git archive` 提取指定提交的 Core 到临时目录，保留旧版 C# 与包版本，仅将临时工程目标设为 .NET 10，附加 `upgrade-writer.cs.txt` 作为独立写入程序。编译旧版可能产生已弃用 API 的警告。与仓库样本逐份比较（忽略行尾差异）；SQLite 或压缩库版本变化也可能改变二进制输出，应先复核来源。`verify-library.cs` 另验 v0.18.5 和当前版本双向读写。这些都不代替旧版运行时、安装器或中断升级实机验收。

## 新增迁移或正式版本
1. 提高 `EntryStore.SchemaVersion` 时，把能写出前一个结构的固定提交追加到生成器的 `schemas`，按需补生成逻辑与旧值断言。测试按版本号枚举，缺文件直接失败。
2. 新正式版本的提交可用后，更新生成器 `releases` 和测试 `Stable`。对新设置写入非默认样例，并审查 `settings-current.delta.json`，将已发布字段移入对应正式样本。不要用用户的配置文件代替。
3. 只在明确要刷新样本时运行 `dotnet run --file tools/checks/generate-upgrades.cs -- --write`；检查 diff，保留旧样本的原始语义，再执行上面的复现命令。
