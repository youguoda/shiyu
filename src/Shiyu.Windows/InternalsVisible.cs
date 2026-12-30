// HotkeyRegistry 的注册/注销出口是 internal 的测试接缝：作用域热键与注册表
// 退役的交界（票 41）要有测试，而测试不能去占真实的全局热键。
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Shiyu.Windows.Tests")]

// ImageText 的 OCR 独占锁（ExclusiveAsync / RecognizeLockedAsync）与 OcrModule 共用：
// 「重查缓存 → 识别 → 写回」必须在同一把锁里，否则点击会漏掉后台刚写回的字。
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Shiyu.App")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Shiyu.App.Tests")]
