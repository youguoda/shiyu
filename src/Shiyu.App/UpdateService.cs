using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using Shiyu.Core;

namespace Shiyu.App;

/// <summary>
/// 更新通道的 App 侧薄壳（票 09）：取清单、下载、验签、解压的编排都在
/// Core 的 <see cref="UpdateOrchestrator"/> 里（可单测）；这里只剩离不开
/// 这个进程的两件事——报告当前版本，以及把已暂存的更新交给第二个进程
/// 去替换安装目录（一个运行中的应用换不了自己的文件）。
/// </summary>
internal sealed class UpdateService
{
    internal UpdateOrchestrator Orchestrator { get; }
    private readonly string _dataDirectory;

    public UpdateService(string dataDirectory, UpdateChannel? channel = null, HttpClient? http = null)
    {
        _dataDirectory = dataDirectory;
        Orchestrator = new UpdateOrchestrator(
            http ?? HttpClients.Shared,
            dataDirectory,
            channel,
            userAgent: $"Shiyu/{Current.Text}");
    }

    /// <summary>
    /// 比较和展示共用带预发布尾巴的版本号：同号正式版必须能覆盖候选版。
    /// </summary>
    public static UpdateVersion Current => UpdateVersion.Parse(CurrentDisplay) ?? AssemblyVersion;

    private static UpdateVersion AssemblyVersion
        => UpdateVersion.Parse(typeof(UpdateService).Assembly.GetName().Version?.ToString(3)) ?? new UpdateVersion();

    /// <summary>
    /// 给用户看的版本：InformationalVersion 带着 -rc1 尾巴（AssemblyVersion
    /// 存不下它），源链接补在 + 后面的提交哈希不展示。丢了这个尾巴，rc 用户
    /// 在关于页看到的就是一个说谎的 0.9.0。
    /// </summary>
    public static string CurrentDisplay
    {
        get
        {
            var informational = typeof(UpdateService).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            var text = informational?.Split('+')[0];
            return text is { Length: > 0 } ? text : AssemblyVersion.Text;
        }
    }

    /// <summary>The staged swap has this many attempts to see the old process out.</summary>
    private static readonly TimeSpan OldProcessTimeout = TimeSpan.FromSeconds(15);

    public Task<UpdateCheck> CheckAsync(CancellationToken cancel = default)
        => Orchestrator.CheckAsync(cancel);

    /// <summary>
    /// Starts the staged copy with the finalizer command and exits this
    /// instance. The two-phase shape is what keeps the old version bootable:
    /// the swap only happens once this process is gone, and only after a
    /// backup exists.
    /// </summary>
    public bool TryApplyAndRestart()
    {
        var stagedExe = Path.Combine(UpdateStaging.StagedDirectory(_dataDirectory), "Shiyu.App.exe");
        Trace($"apply: staged exists={File.Exists(stagedExe)}");
        if (!File.Exists(stagedExe))
        {
            return false;
        }

        // Trailing backslashes trimmed on purpose: BaseDirectory ends with
        // one, and a backslash directly before a closing quote escapes it in
        // Windows command-line parsing — the finalizer would then receive a
        // mangled argument list and fall through as a normal application.
        var installDirectory = AppContext.BaseDirectory.TrimEnd('\\');
        var backup = Path.Combine(UpdateStaging.Root(_dataDirectory), "backup").TrimEnd('\\');

        var arguments =
            $"--finalize-update {Environment.ProcessId} " +
            $"\"{installDirectory}\" \"{backup}\" \"{_dataDirectory.TrimEnd('\\')}\"";

        try
        {
            // using：记下 pid 后立即还句柄（O-43）。Dispose 不杀进程——
            // 交接出去的 finalizer 自己要活到替换完成。
            using var finalizer = Process.Start(
                new ProcessStartInfo(stagedExe, arguments) { UseShellExecute = false });
            Trace($"apply: finalizer pid={(finalizer is null ? "null" : finalizer.Id.ToString())}");
            if (finalizer is null) return false;
        }
        catch (Exception failure)
        {
            // 安装没能交接出去（O-24）：用户点了"安装"却停在原地，这里没法
            // 从服务够到窗口——留给日志与托盘兜底去说。
            Log.Event(LogEvent.UpdateApplyFailed, failure, ("stage", 1));
            Trace("apply: start failed " + failure.Message);
            return false;
        }

        System.Windows.Application.Current.Shutdown();
        return true;
    }

    private static void Trace(string line)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shiyu-apply.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch (Exception failure) when (
            failure is IOException or UnauthorizedAccessException)
        {
            // expected: 落 trace 失败——trace 自己不能成为它要记录的故障。
        }
    }

    /// <summary>
    /// The finalizer entry, run by the staged copy before any of the
    /// application starts: swap the install, restart the real application,
    /// and never show a window. Null means normal startup. Exit 0 only after
    /// applying and launching, 1 for no swap, 2 for incomplete recovery and
    /// 3 when installed successfully but the new process could not start.
    ///
    /// Arguments: <c>--finalize-update &lt;old pid&gt; &lt;install dir&gt; &lt;backup dir&gt; &lt;data dir&gt;</c>
    /// </summary>
    public static int? TryRunFinalizer(string[] arguments)
    {
        if (arguments.Length != 5 || arguments[0] != "--finalize-update"
            || !int.TryParse(arguments[1], out var oldProcessId))
        {
            return null;
        }

        var installDirectory = arguments[2];
        var backup = arguments[3];
        var staged = AppContext.BaseDirectory;
        var dataRoot = arguments[4];

        var outcome = UpdateApply.Finalize(
            staged,
            installDirectory,
            backup,
            oldProcessId,
            pid => WaitForExit(pid, OldProcessTimeout));

        Trace($"finalize: outcome={outcome} staged={staged} install={installDirectory}");

        if (outcome != ApplyOutcome.Applied)
            return outcome == ApplyOutcome.RecoveryRequired ? 2 : 1;

        try
        {
            using var restarted = Process.Start(new ProcessStartInfo(
                Path.Combine(installDirectory, "Shiyu.App.exe"))
                { UseShellExecute = false, WorkingDirectory = installDirectory });
            return restarted is null ? 3 : 0;
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Event(LogEvent.UpdateApplyFailed, failure, ("stage", 4));
            Trace($"finalize: launch failed {failure.GetType().Name}");
            return 3;
        }
        finally
        {
            // Never delete the staged directory this process runs from.
            UpdateStaging.CleanAfterApply(dataRoot);
        }
    }

    private static bool WaitForExit(int processId, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch (ArgumentException)
        {
            // Already gone — that is the good case.
            return true;
        }
    }
}
