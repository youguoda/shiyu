#if DEBUG
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using Shiyu.Core;

namespace Shiyu.App;

public partial class App
{
    // The process drill only observes a normal isolated startup and asks
    // it to exit. It cannot supply a package or request an installation.
    private async void ProbeUpdateSnapshot(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || !DebugOverrides.FakeBackend
            || DebugOverrides.ProbeDirectory is not { } directory || shell.Clipboard is not null) return;
        var path = Path.Combine(directory, $"snapshot-{Environment.ProcessId}.json");
        try
        {
            var rows = shell.Store.Recent(18).Select(row => shell.Store.Get(row.Id)!).OrderBy(e => e.Id)
                .Select(e => new
                {
                    e.Id, e.Kind, e.Text, e.SourceApp, e.CreatedAt, e.Files, e.ThumbnailPng, e.OriginalPath,
                    e.ImageWidth, e.ImageHeight, e.IsPinned, e.Favorite, e.Note, e.UseCount, e.GroupId, e.Tags,
                }).ToArray();
            var snapshot = new
            {
                version = UpdateService.CurrentDisplay, pid = Environment.ProcessId, folder = AppContext.BaseDirectory,
                count = shell.Store.Count(), images = rows.Count(e => e.Kind == EntryKind.Image),
                digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rows))),
            };
            File.WriteAllText(path + ".part", JsonSerializer.Serialize(snapshot));
            File.Move(path + ".part", path);
            var signal = Path.Combine(directory, $"close-{Environment.ProcessId}");
            for (var i = 0; i < 900 && !File.Exists(signal); i++) await Task.Delay(50);
            Shutdown(File.Exists(signal) ? 0 : 1);
        }
        catch (Exception failure)
        {
            // expected: the parent treats any incomplete snapshot or nonzero exit as failure.
            Log.Event(LogEvent.UpdateApplyFailed, failure);
            Shutdown(1);
        }
    }
}

internal sealed partial class UpdateWindow
{
    // Every request, including retries and mirrors, terminates in this handler.
    // The fake exe is text. No launch path or real installer is used here.
    private sealed class FixtureSource : HttpMessageHandler
    {
        private readonly byte[] _package;
        private readonly byte[] _signature;
        internal string PublicKey { get; }
        internal string Mode { get; set; } = "signed";
        internal int Transfers;
        internal int Checks;
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;

        internal FixtureSource()
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var output = zip.CreateEntry("Shiyu.App.exe").Open();
                output.Write("new fixture"u8);
            }
            _package = buffer.ToArray();
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            PublicKey = key.ExportSubjectPublicKeyInfoPem();
            _signature = key.SignData(_package, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }

        private sealed class HeldStream(FixtureSource owner, byte[] package) : MemoryStream(package)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position == 0) return Read(buffer.Span[..Math.Min(buffer.Length, (int)Length / 2)]);
                owner.Blocked.TrySetResult();
                await owner.Resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
                owner.Cancelled = cancellationToken.IsCancellationRequested;
                cancellationToken.ThrowIfCancellationRequested();
                return Read(buffer.Span);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var path = request.RequestUri!.AbsolutePath;
            const string asset = "shiyu-win-x64.zip";
            HttpContent content;
            if (Mode == "offline") throw new HttpRequestException("fixture offline");
            if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                Checks++;
                var assets = new[] { (name: asset, size: _package.Length), (name: asset + ".sig", size: _signature.Length) };
                content = new StringContent(JsonSerializer.Serialize(new
                {
                    tag_name = "v99.0.0", body = "fixture notes",
                    assets = assets.Take(Mode == "missing" ? 1 : 2)
                        .Select(a => new { a.name, a.size, browser_download_url = "https://fixture.invalid/" + a.name }),
                }));
            }
            else if (path == "/" + asset)
            {
                Transfers++;
                content = Mode == "held" ? new StreamContent(new HeldStream(this, _package)) : new ByteArrayContent(_package);
            }
            else if (path == "/" + asset + ".sig")
            {
                content = new ByteArrayContent(Mode == "wrong" ? [0, 1] : _signature);
            }
            else return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    internal static async void ProbeUpdateFlow(AppShell shell)
    {
        if (!shell.IsProbe || DebugOverrides.ProbeClipboard || !DebugOverrides.FakeBackend
            || DebugOverrides.ProbeDirectory is not { } directory) return;
        var log = new StringBuilder();
        using var source = new FixtureSource();
        using var http = new HttpClient(source);
        var install = Directory.CreateDirectory(Path.Combine(directory, "fixture-install")).FullName;
        var exe = Path.Combine(install, "Shiyu.App.exe");
        var root = UpdateStaging.Root(directory);
        var stage = "start";
        int handoffs = 0;
        UpdateWindow? window = null;
        void Check(string name, bool condition) => log.AppendLine($"{name}={condition}");
        static void Click(ButtonBase button)
        {
            if (!button.IsVisible || !button.IsEnabled) throw new InvalidOperationException("button");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        static async Task Until(Func<bool> ready)
        {
            for (var i = 0; i < 200 && !ready(); i++) await Task.Delay(20);
            if (!ready()) throw new TimeoutException();
        }
        bool Handoff()
        {
            handoffs++;
            if (source.Mode != "apply") return false;
            var outcome = UpdateApply.Finalize(UpdateStaging.StagedDirectory(directory), install,
                Path.Combine(root, "backup"), null, _ => true);
            if (outcome != ApplyOutcome.Applied) return false;
            UpdateStaging.CleanAfterApply(directory);
            UpdateStaging.CleanStagedIfIdle(directory);
            return true;
        }
        async Task Open(string mode)
        {
            stage = mode;
            window?.Close();
            source.Mode = mode;
            window = new UpdateWindow(new UpdateOrchestrator(http, directory, publicKeyPem: source.PublicKey), Handoff)
                { ShowActivated = false };
            window.Show();
            await Until(() => window._check.IsEnabled && window._install.IsEnabled);
        }
        try
        {
            File.WriteAllText(exe, "old fixture");
            var entries = shell.Store.Count();
            Check("version", UpdateVersion.Parse(UpdateService.CurrentDisplay) == UpdateService.Current);
            if (UpdateVersion.Parse(UpdateService.CurrentDisplay) is { Prerelease: not null } candidate)
            {
                var stable = new ReleaseManifest(candidate with { Prerelease = null }, "", default, []);
                if (!stable.IsNewerThan(UpdateService.Current)) throw new InvalidOperationException("rc ordering");
            }
            await Open("signed");
            Check("manifest", window!._latestLabel.Text.Contains("99.0.0") && window._notes.Text == "fixture notes"
                && source.Transfers == 0 && handoffs == 0);
            source.Mode = "offline";
            Click(window._check);
            await Until(() => window._check.IsEnabled);
            Check("offline", !window._install.IsEnabled && window._notes.Text.Length == 0
                && !window._latestLabel.Text.Contains("99.0.0") && window._status.Text.Contains("网络"));

            foreach (var refusal in new[] { "missing", "wrong" })
            {
                await Open(refusal);
                Click(window!._install);
                await Until(() => window._check.IsEnabled);
                Check(refusal, window._status.Text.Contains("签名") && handoffs == 0 && !Directory.Exists(root)
                    && window._progress.Value == 0 && source.Transfers == (refusal == "missing" ? 0 : 1));
            }

            await Open("held");
            Click(window!._install);
            await source.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => window._progress.Value > 0);
            Check("partial", window._progress.Value < 1 && !window._install.IsEnabled && !window._check.IsEnabled
                && File.Exists(UpdateStaging.InstallerPath(directory) + ".partial"));
            var old = window;
            await Open("signed");
            Click(window!._install);
            source.Resume.TrySetResult();
            await Until(() => window._staged || window._check.IsEnabled);
            Check("reopen", source.Cancelled && old._closing.IsCancellationRequested && !old._staged
                && source.Transfers == 3 && window._staged && UpdateStaging.ReadPending(directory)?.Version == "99.0.0");
            window.Close();
            window = null;
            await Task.Delay(800);
            Check("closeReady", handoffs == 0 && File.ReadAllText(exe) == "old fixture");

            await Open("refused");
            Click(window!._install);
            await Until(() => handoffs > 0);
            Check("handoff", handoffs == 1 && window._check.IsEnabled && window._status.Text.Contains("未启动")
                && window._progress.Value == 0 && !window._staged && File.ReadAllText(exe) == "old fixture");
            stage = source.Mode = "apply";
            Click(window._check);
            await Until(() => window._check.IsEnabled && window._install.IsEnabled);
            Click(window!._install);
            await Until(() => handoffs == 2);
            Check("applied", File.ReadAllText(exe) == "new fixture" && source.Checks == 7
                && source.Transfers == 5 && !File.Exists(UpdateStaging.InstallerPath(directory))
                && !Directory.Exists(UpdateStaging.StagedDirectory(directory)) && UpdateStaging.ReadPending(directory) is null);
            Check("data", entries == 17 && shell.Store.Count() == entries && shell.Store.CountTranslationLog() == 0);
        }
        catch (Exception failure)
        {
            // expected: only report a stage and exception type in the isolated log.
            log.AppendLine($"error={stage}:{failure.GetType().Name}");
        }
        finally
        {
            source.Resume.TrySetResult();
            window?.Close();
            var path = Path.Combine(directory, "update-flow.log");
            File.WriteAllText(path + ".part", log.AppendLine("done").ToString());
            File.Move(path + ".part", path);
        }
    }
}
#endif
