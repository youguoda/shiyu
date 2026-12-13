# 06 — 虚拟化列表量尺寸时抛「高度必须为非负值」

**来源：** 用户日志 2026-10-19 14:12（当时是 0.17.1）
**Status:** needs-info（等下一次发生，用票 04 之后的完整栈定位）

**现象：** `AppCrash ex=ArgumentException: 高度必须为非负值。`，栈顶 `VirtualizingStackPanel.ExtendViewport` ←
`IsExtendedViewportFull`。UI 线程的全局兜底接住了（`Handled = true`），进程没死，用户看到托盘一句「拾语遇到一个错误」。
前后 20 秒内日志只有两次 SettingsSaved，没有复制。

**已知的：**
- 首帧的参数 `IHierarchicalVirtualizationAndScrollInfo` 是分组（层级）虚拟化才走的路。全仓库开了分组虚拟化的只有
  历史窗口的主列表 `LibraryList`（`IsVirtualizingWhenGrouping` + Recycling，行高按数据写 56 / 72）——头号嫌疑，**未证实**。
- 另外两个像素滚动的虚拟化列表：翻译记录页 `LogList`、窄条列表（CacheLength 1 页）。
- 日志原来只留三帧 WPF 内部签名，看不出是哪个列表；票 04 之后能看到 `GroupItem` 这一层与应用自己的帧。

**下一步：** 再发生一次就有足够的栈。若证实是 `LibraryList`，候选修法是改动分组/重载时机或把缓存单位换成 Item，
修之前先用探针在分组切换与批量删除时复现。

## Comments

2026-12-12 · `2032689` 后的 .NET 10 工作区。Debug 构建成功后运行
`powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File tools/probes/run-all.ps1 -SkipCoexistence -Strict -Name library-layout`。
240 条合成图文，置顶和四个日期分段，滚动到底再回顶；交替 760×480 / 1100×700，筛组后跨四个日期选中两图两文、
外部改组名触发重载、批删、撤销、切空结果。12/12 轮保留选择并成功撤销，Dispatcher 未捕获异常。

另行复现并修复两件事：当前模板未命名滚动容器，原先只能加载 100/240，修复后 240/240 且吸顶正确；
撤销后缩略图在、识别文字丢失，按图内文字命中从 0/24 恢复到 24/24。二者均未证明与旧版负高度有关。
保留 `needs-info`。复发时请附版本、窗口、操作顺序和脱敏完整栈（保留 WPF 与应用方法名，不附剪贴板内容或路径）。

2026-12-13 · 补 4 项跨线程刷新检查。首次 9/12，连续后台改组名出现重复刷新，与本窗写入重叠时漏掉外部刷新，关窗后排队的刷新仍会执行。改用与窄条共用、按显示周期管理的刷新订阅后 12/12：8 次后台改组名合并为一次重建，保留三条逆序选择的实际操作顺序。仍未复现原始负高度异常，不据此关闭本票。
