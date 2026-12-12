# 维护基线：.NET 10 迁移验收

2026-12-12，接续[首批交互回归](verification.md)。旧版是正式发布的 `v0.18.4`（`2cfabca`）。`0.18.5-net10.1` 仅用于本地版本比较与打包演练，不是发布标签。

## 旧版交付证据

- `master` 和 `v0.18.4` 所指提交相同。推送时 Git 提示分支所需的两项状态检查尚未回报；本机 GitHub CLI 没有登录，未从 Actions 读取状态。
- 用与 0.18.3 相同的更新代码检查公开通道，看到 0.18.4、安装包和 ZIP 两套附件及 `latest.json`。客户端完成 ZIP 下载、内置公钥验签、SHA-256 校验与解压，待更新版本和产物版本匹配 `0.18.4+2cfabca343fa60116ea5cb16e5a1410dd0a41968`。未操作用户安装目录。
- 免费引擎直连：必应会话及八种语言通过；腾讯备用通道前两项超时，其余六项按脚本规则不再请求。系统默认网络快速对照中腾讯也超时。该项未通过，已写入正式版已知问题。

## 迁移与复现

本机默认工具链保留 9.0.319，10.0.405 安装在独立的用户目录。已经能在仓库根目录解析 10.0 SDK 的机器不需要额外操作。本机新开 PowerShell 终端时可只为当前会话运行：

```powershell
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\mise-shiyu-sdk\dotnet-root"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet --version
```

1. 用独立的 10.0.405 SDK（WindowsDesktop 10.0.16）运行 `dotnet restore Shiyu.sln`、`dotnet build Shiyu.sln -t:Rebuild -c Release --no-restore`、`dotnet test Shiyu.sln -c Release --no-build` 和 Debug 应用构建。Core 2211、Windows 26 项通过。两个独立工具和四个技术样例分别通过 Release 构建。
2. `tools/build-paths.ps1` 从项目文件定位产物。PowerShell 5.1 默认路径读取新目录；隔离种子工具写入及读回 17 条合成记录。静态检查、Debug 隔离、汇总器 14 个退出码用例通过。两个工作流在本地通过 YAML 解析；远端尚未运行维护分支。
3. C# 14 属性访问器不再用 `field` 作局部变量。备份使用一次性 PBKDF2 API，格式保持不变。`BackupTests.Restores_encrypted_archive_written_by_release_0_18_4` 用旧版正式程序集生成的合成备份核验正文、收藏、备注和设置。另用新版程序集读旧数据库、改合成备注、导出加密备份，再用 0.18.4 程序集反向导入，四项均一致。
4. 用发布流程同款参数构建自包含 win-x64 包，便携 Inno Setup 成功打包。按[发布检查清单](../../docs/release-checklist.md)运行 `tools/installer/verify-upgrade.cs`，只在临时副本中从 .NET 9.0.23 升到 10.0.16：锁文件时核对 409 个旧文件均未改变，解锁后核对 415 个候选文件全部匹配。未实装、启动或卸载正式客户端。
5. 桌面回归沿用首批 21 组的范围及原门槛。第一轮 144 过、3 失败、0 跳过：整段与逐句流式输入最大 197 / 163 ms，最长 UI 工作 189 / 176 ms；小图缩小排队 P95 58.7 ms。其间有并行打包，不能据此推断因果。单独重跑 `stream-jank,preview-zoom-perf` 得到 19 过、0 失败、0 跳过，流式最大 53 / 19 ms，缩小 P95 37.5 ms。持续逐帧监测时部分输入仍超标。
6. 最终按 0.18.4 的顺序重跑全部所选窗口检查，期间不并行构建。两批均用 `net10.0-windows10.0.17763.0` 的 Debug 程序，42 + 105 项通过，0 失败、0 跳过。整段与逐句输入最大 55 / 18 ms，P95 2 / 6 ms；4K 与小图缩小排队 P95 43.8 / 30.7 ms；平移后固定点漂移 0.011 DIP。持续逐帧观察时这两张图的缩小排队 P95 分别为 74.6 / 51.9 ms，未满足混合负载目标。

维护分支合入前，仍要在可丢弃的 Windows 环境做安装、启动与卸载冒烟；混合负载下的重复采样、真实输入法及跨屏行为另验。不要将文件级核验当成用户机器上的完整升级。
