# 10WH · 图片复制与贴回路径（PNG 原字节复用 / 编码前判重 / BuildDib 单缓冲 / 预览原图缓存释放）

## 结论

| 项 | 改动前 | 改动后 | 倍数 |
|---|---|---|---|
| `RenderAsync` 唯一图 1080p（PNG 源） | 25.2–29.9 ms | 5.2–5.4 ms | **~5.0×** |
| `RenderAsync` 唯一图 4K 平图（PNG 源） | 108.7–111.3 ms | 16.6–17.5 ms | **~6.3×** |
| `RenderAsync` 唯一图 4K 噪声截图（27.7 MB PNG） | 716.7–726.5 ms | 114.5–114.7 ms | **~6.3×** |
| 重复图（真实 `ClipboardPipeline`，同 PNG 连发两次）1080p | 26.5 ms | 3.0 ms | **~8.9×** |
| 重复图 4K 平图 | 105.8 ms | 9.4 ms | **~11.2×** |
| 重复图 4K 噪声 | 730.9 ms | 103.9 ms | **~7.0×** |
| `BuildDib` 4K 分配/次 | 63.28 MiB（两个 33 MB 缓冲） | 31.66 MiB（单缓冲） | **−50%** |
| `BuildDib` 4K 耗时 | 12.4–12.6 ms | 8.0–9.0 ms | ~1.4× |
| `BuildDib` 4K 5 次调用 gen2 | +2 | +1 | — |
| `BuildDib` 1080p 分配/次 | 15.82 MiB | 7.92 MiB | −50% |
| `PreviewWindow._originals`（轻量隐藏 / 关闭） | 保留 4 张按屏幕像素解码原图（2K@150% 实测 ~30.4 MiB，4K 41.5+） | 清空；释放后迟到的后台解码不再回填 | 归零 |

Impact: **Medium-High** · Risk: **Low**。全部为内部实现优化，不改默认行为、不新增 UI、不改数据库 schema。

## 改了什么

1. **PNG 源复用原字节（`src/Shiyu.Windows/WindowsClipboardImage.cs`）**
   - `FullPng`：`_isPng` 且 `PngSize.Read(_raw)` 通过、且 IHDR 尺寸与解码后的位图尺寸一致时直接返回 `_raw`（零拷贝、零重编码）；否则回退到 `Encode(bitmap)`。
   - 原字节是应用发布的精确 PNG，比 WIC 重编码更忠实（保留原始像素格式 / alpha / ICC / 元数据，不做二次量化）。
   - `Decode` 仍保留用于尺寸、缩略图（240px）与指纹；`Decode` 结果 `Freeze()`，以便 `Prepared` 跨线程交给编码段。
   - DIB 源路径完全不变（包装 BMP 文件头后仍走 `Encode`）。
2. **指纹提前 + 编码前判重（`ClipboardSnapshot.cs` / `ClipboardPipeline.cs`）**
   - `IClipboardImage` 新增带默认实现的 `PrepareAsync()`（默认包装 `RenderAsync()`，`RenderedImage` 自身也实现 `IPreparedImage`，旧假实现零改动即可编译）。
   - `WindowsClipboardImage.PrepareAsync` 在调用线程同步解码（管道在后台串行任务链上调用），`Prepared.EncodeAsync` 也在同一条链上同步执行：WPF 的解码帧带创建线程亲和性，`Freeze()` 并不能解除，跨线程搬 `TransformedBitmap`/`PngBitmapEncoder` 会抛 `InvalidOperationException`（首轮 CI 抓到，已修并加后台线程测试）。
   - `ClipboardPipeline.RecordImage` 先 `PrepareAsync()` 拿指纹，命中 `followsImage && Fingerprint != 0 && _lastImageFingerprint == Fingerprint` 直接 `return`——不编码整图/缩略图、不落盘、不入库、不触发 `ImageRecorded`、不更新 `_lastImageFingerprint`（与改动前 return 语义一致）。
   - 中间夹了文字/文件时 `followsImage` 为假，照常登记（有测试）；`Fingerprint == 0` 永不折叠（有测试）。
   - 失败路径仍清 `_lastImageFingerprint = 0` 并触发 `ImageFailed`。
3. **`BuildDib` 单缓冲（`WindowsClipboardImage.cs`）**
   - `FormatConvertedBitmap.CopyPixels(dib, stride, 40)` 直接写入最终 `byte[40 + stride*height]` 的像素区，再用一行租来的 `row` 原位交换上下行。输出与旧两缓冲实现**逐字节一致**（基准里的 SHA-256 相同；测试里带参考实现逐字节对比）。
4. **预览原图缓存释放（`PreviewWindow.xaml.cs` / `BarWindow.xaml.cs`）**
   - 新增 `PreviewWindow.ReleaseOriginals()`：清空 `_originals`；若窗口不可见同时清 `ImageHost.Source`；`_originalsReleased` 计数使释放前仍在途的后台解码不再回填缓存。
   - `BarWindow.EnterLightweight()` 调用 `_preview?.ReleaseOriginals()`；`PreviewWindow.Closed` 处理器也调用。
   - **未动 `TakeDown`**：`probe-preview-decode-cost` 的 warm 路径（Show→TakeDown→Show）依旧命中缓存。

## 验证

环境：Release 配置、热点缓存；独立基准 `%TEMP%\10wh-img-bench`（`ImgBench` 对 e0c8ec2 源码副本，`after\ImgBenchAfter` 对当前工作树）；`PrepareAsync` 单独计时与重复循环在 `probe-dup` / `probe-dup-base`。

### 基准（Release，3–7 次中位）
- before 日志：`baseline.log`、`duploop-base.log`；after：`after.log`、`duploop.log`。
- 唯一图 `RenderAsync`：alloc 4K 噪声 121,243 KiB → 352 KiB；4K 平图 459 KiB → 38 KiB。
- 复测（修正线程亲和性后，`after2.log`）：1080p 5.09 ms / 4K 平图 18.06 ms / 4K 噪声 113.25 ms；重复图 2.97 / 9.44 / 103.87 ms，`entries=1 recorded=1 files=1`。
- 重复图：`entries=1 recorded=1 files=1`（未落盘、未入库、未触发 `ImageRecorded`）。
- `PrepareAsync` 单独：1080p 2.87 ms / 4K 平图 11.92 ms / 4K 噪声 107.27 ms。
- `BuildDib` 4K SHA-256 前后均为 `F1FA955D…A75EF`（逐字节一致）。

### 构建 / 测试 / 静态检查
- `dotnet build Shiyu.sln -c Release`：0 警告 0 错误。
- `dotnet test Shiyu.sln -c Release --no-build`：Core 2826 / Windows 109 / App 214 全绿。
- Debug 构建 `src/Shiyu.App` 0 警告 0 错误；`tests/Shiyu.App.Tests -c Debug` 218 全绿。
- `tools/checks/no-silent-catch.ps1`、`no-hardcoded-tokens.ps1`、`no-release-probes.ps1`、`scan-release-overrides.ps1`（App/Core/Windows 三个 DLL）全部 clean。

### 契约与边界回归（降风险硬化）
- `IClipboardImage.PrepareAsync` 默认实现：只实现 `RenderAsync` 的旧式 fake 经默认成员仍只调用一次 `RenderAsync`，并照常按指纹折叠重复（`An_image_that_only_implements_RenderAsync_still_deduplicates_through_the_default_prepare`）。
- `Fingerprint == 0`：即使 `_lastImageFingerprint == 0`，零指纹图不被误折叠（`A_zero_fingerprint_is_never_collapsed_through_PrepareAsync_even_when_the_last_one_is_zero`）。
- 失败/取消：`PrepareAsync` 抛出（含 `OperationCanceledException`）时触发 `ImageFailed`、不落盘、不入库、不触发 `ImageRecorded`，并清空 `_lastImageFingerprint`（`A_failed_prepare_is_reported_and_leaves_nothing_behind`、`A_failure_clears_the_last_fingerprint_so_the_next_same_image_is_recorded`）。
- `BuildDib` 单缓冲：与旧两缓冲参考实现逐字节一致，覆盖 1×1、3×2、5×3、4×4、7×1、13×7、2×5、1×9（含奇数行、高度 1、宽度非 4 倍数）；另有底向上行序断言。
- PNG 原字节直存边界：IHDR 尺寸与解码尺寸不一致时回退重编码；非 PNG 字节绝不直传；带 alpha 的 PNG 保留原字节且缩略图/指纹可解。
- `ReleaseOriginals`：`KeepOriginal` 超过 4 条截断；`ReleaseOriginals` 清空并清隐藏时的 `ImageHost.Source`；`TakeDown` 单独调用不清缓存；`Close` 清缓存（`tests/Shiyu.App.Tests/PreviewOriginalsTests.cs`）。

### 探针（Debug，`run-all.ps1 -SkipCoexistence -Strict`）
- `preview-image,preview-decode-cost,preview-churn,bar-sharp,library-layout,interactions,recording`：91/91 PASS（71 s）。
  - `perf:decode-cold-4k` coldMs=101、`perf:decode-warm-cache` warmMs=5、`perf:decode-off-thread` inputMaxMs=88。
  - `flow:churn-originals-cap` originals=1（cap 4），working set +0 MB，handles +0。
- `probe-image-paste.ps1`（动真剪贴板，脚本自行保存/恢复文本）：`flow:image-paste-pastes-the-image` PASS。

## 恶劣条件与残余风险
- **4K 噪声截图**仍是 105 ms 级：成本是 WIC 解压 27.7 MB 压缩 PNG 本身（reuse-raw 后 decode+thumb+fp），这一项未动；若要再快需避开整图解码（改变指纹/缩略图语义，属后续）。
- **原字节 PNG 的下游兼容**：`ImageArchive.Save`（不透明字节）、OCR（`BitmapDecoder`，与原来解 `_raw` 同一个解码器）、预览/窄条/详情（WPF `BitmapImage`）、备份（原文件打包 + `PngSize.Read`）均兼容；`FullPng` 是合法 PNG 且尺寸与解码一致，否则回退重编码。极端畸形 PNG 可能被 `Decode` 拒绝，行为与改动前一致。
- **接口新增默认成员**：`IClipboardImage.PrepareAsync` 有默认实现，仓内假实现零改动；未来若新增实现不覆写 `PrepareAsync`，仍按 `RenderAsync` 一次编码（正确，只是没有提前判重收益）。
- **`_originals` 释放时机**：只在 `EnterLightweight`（隐藏且开启轻量）与 `Closed` 清；`TakeDown` 不清，因此 `probe-preview-decode-cost` warm 路径不受影响。未开启轻量时隐藏仍保留缓存（与设置承诺一致）。
- `BuildDib` 未做 `ArrayPool`（需改 `ClipboardWriterTests` 夹具的数组生命周期，留作后续）；当前单缓冲已把 4K 分配减半并减少 LOH 压力。
- 基准是合成图（WPF 渲染的平图/噪声图），绝对耗时随机器/图内容变化；倍数来自同机同源 before/after 对比。
