# 11 — 词典查询被取消也记成 error

**来源：** 用户日志 2026-10-19 16:13 `DictionaryLookupFailed leg=1 ex=TaskCanceledException`（LLM 词典那条腿）
**Status:** needs-triage

**现象：** `LlmDictionaryApi`、`FreeDictionaryApi`、例句补全三处都是 `catch (Exception)` 一律记 error。HTTP 超时与调用方
主动取消（关了面板、换了词）都抛 `TaskCanceledException`，日志里分不出来。影响只是词典卡少一块，不打扰用户。

**可能的修法：** 调用方已取消（`cancellation.IsCancellationRequested`）时安静返回 null、不记日志；真超时照记。
动手前先确认面板关闭时是否真的会取消这条查询。

## Comments

2026-12-12 · 回查 `2032689`：旧面板没有把可取消令牌传给词典调用，关窗只是拒收结果。
不能凭当时一行 `TaskCanceledException` 判断是用户取消还是超时。现在 `DictionaryCardSession` 为每轮查询持有令牌，
换词、停止、切改写、关窗会取消正在进行的阶段；切回时复用已经拿到的卡，只续取未完成部分。
主动停止后即使连接以网络异常收尾，也不记故障、不继续请求备用词典。独立超时和网络故障仍带 `leg`。

`DictionaryCancellationTests` 和 `DictionaryCardSessionTests` 验证取消、超时与迟到。仓库内 Release 的
`FullyQualifiedName~Dictionary` 共 113 项通过（含随包离线词典）；Debug `panel-templates` 的
`panel-dictionary-cancel`、`panel-dictionary-resume` 已在隔离窗口通过。后端若自行忽略取消，仍须等它退出才释放资源。
