# 拾语发布检查清单

每次打 tag 发布前逐项过一遍。来源：Glossy 调研红旗教训
（docs/research/2026-09-27-glossy-analysis.md §7、票 38）。

## 版本与源码一致性（票 38 守则）

- [ ] tag 名就是版本号：release.yml 从 tag 取版本、以 `-p:Version=` 传给 publish（csproj 里不写版本），人工复核关于页显示的版本与 tag 一致
- [ ] release notes 里描述的**每个功能**，都能在**这个 tag 的源码**里指出来源
      文件/提交——描述超前于源码 = 红旗（Glossy v1.5.x 事故）
- [ ] CHANGELOG 已更新且与 release notes 一致，无 "TODO: translate" 残留

## 候选实机验收（G-17）

- [ ] 在独立测试桌面、合成数据上完成 [v7 核心回归](manual-test-v7.md#核心回归) R1–R20 和本包至少一个主兼容格。记录候选编号、完整提交、日期、实际环境、产物哈希、个人复核决定和脱敏证据编号；不要把旧包或 Debug 的结果转签给当前候选。
- [ ] 依照 [记录与复核](manual-test-v7.md#记录与复核)，在 .NET 10 工作树执行 `dotnet run --file tools/checks/manual-acceptance.cs -- check $record $package`，核验原包和对应记录。`FAIL`、未执行、跳过、拒绝及错包均须先处理。CI 中的合成自测不产生候选通过记录。
- [ ] 季度另核 [72 格兼容矩阵](manual-test-v7.md#兼容矩阵)；本次影响的[专项](manual-test-v7.md#专项复核)按范围留证。更新发布说明前核对真实数据边界、联网目标、性能超标和未复现异常，不得用通过的子集抵扣。
- [ ] 评估 1.0 时查完整登记簿，`pair` 核对连续两份候选的实机记录和原包；另核真人任务、真实安装升级回滚、长稳与兼容结果。未达到时继续 0.x。任何脚本通过都不授权推送、打标签或发布。

## 构建与产物

- [ ] `dotnet test Shiyu.sln -c Release` 全绿：Core 与平台层两组（release.yml 也各跑一遍，不过不发布）；用例数与上一版对比只增不减，基线记在 [测试矩阵](testing/test-map.md) §6
- [ ] 免费引擎探针（直连）通过：
      `powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\probe-free-engines.ps1 -Route Direct`
      ——必应与腾讯是非正式网页接口，随时可能变（edge.microsoft.com/translate/auth 就是
      一夜之间 404 的），要在发版前自己发现，而不是等用户来报（票 41、ADR-0013）。
      退出码 0 才通过；1 有失败，2 含跳过或无有效结果。离线判定脚本 `test-free-response.ps1` 只回放合成应答，不替代直连。详见[运行说明](../tools/probes/README.md#免费引擎网络探针票-41--adr-0013)。
- [ ] release 构建来自 CI，不来自本地 bin 拷贝
- [ ] 安装包与 zip 各附 `.sha256` 与 `.sig`（release.yml 生成并用内置公钥复验）
- [ ] 更新通道（票 28）的 feed 指向新版本，老版本升级路径实测一次
- [ ] 在已还原 .NET 10 依赖的 Windows 工作树先做[更新窗口与进程交接演练](../tools/probes/README.md#更新与回滚g-12)。
      两次 Debug 构建都来自当前源码；本项不能替代上一个正式版、正式签名或安装器验收。
- [ ] 换运行时时先用旧版已验签的 zip 和候选版自包含发布目录做文件级演练：
      `dotnet run --file tools/installer/verify-upgrade.cs -- <旧版.zip> <候选发布目录>`。
      要求锁定文件后旧文件哈希不变、没有多余文件或目录，解除锁定后新版文件哈希全部匹配。只操作临时副本，不能替代安装、启动与卸载测试。
- [ ] 启动后 1 小时的内存读数，与上一版对比（评审 2026-10-16 F-22）。隔离机装好新版，核准候选进程 ID 为 `$candidatePid`，以相同负载放满 1 小时，读一次记进下面的表：
      `Get-Process -Id $candidatePid | Select-Object StartTime, @{n='WorkingSetMB';e={[int]($_.WorkingSet64/1MB)}}, @{n='PrivateMB';e={[int]($_.PrivateMemorySize64/1MB)}}`
      比上一版明显高（比如高出两成）先查原因再发

## 内容

- [ ] release notes 三段结构：新功能 / 修复 / 已知问题
- [ ] 核对隐私声明与实际发送范围一致：被动记录留在本地；翻译、历史 AI、解释与主动导出按各自入口说明范围，不把主动发送说成完全离线。
- [ ] 截图与实际界面一致（UI 大改后必须重截）

## 内存读数

每次发布记一行（上面「构建与产物」里那一项）。只比同一时长的读数。

| 版本 | 日期 | 启动后 | 工作集 | 私有 | 备注 |
|---|---|---|---|---|---|
| 0.16.1 | 2026-10-16 | 约 12 小时 | 106 MB | 184 MB | 评审 F-22 的读数，不是 1 小时读数；下一版起记 1 小时 |
| 0.17.0–0.17.4 | — | — | — | — | 五个版本发布时都没有记读数（2026-10-21 接手时补记缺口） |
| 0.17.5 | 2026-10-21 17:43 | 约 6.7 小时 | 107 MB | — | 接手时顺手读的，不是 1 小时读数；私有内存没读 |
| 0.17.5 | 2026-10-21 18:42 | 约 7.7 小时 | 168 MB | 294 MB | 同一进程一小时后：私有比 0.16.1 高约六成，过了「高出两成先查原因」的线——查因见 `.scratch/takeover-1021/issues/07-memory-and-summon.md` |
