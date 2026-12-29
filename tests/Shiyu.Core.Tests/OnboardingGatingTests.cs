using Shiyu.Core;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

/// <summary>
/// The recording switches the guide asks about are real gates, not cosmetic
/// checkboxes: off means no entry, ever — and text, the reason the tool
/// exists, has no switch to lose.
/// </summary>
public class OnboardingGatingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 9, 26, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness : IDisposable
    {
        public required TempDatabase Database { get; init; }
        public required EntryStore Store { get; init; }
        public required FakeClipboardMonitor Monitor { get; init; }
        public required ImageArchive Images { get; init; }
        public required ClipboardPipeline Pipeline { get; init; }

        public void Dispose()
        {
            Pipeline.Dispose();
            Store.Dispose();
            Database.Dispose();
            try
            {
                if (Directory.Exists(Images.Directory))
                    Directory.Delete(Images.Directory, recursive: true);
            }
            catch (IOException) { /* best-effort test cleanup */ }
        }
    }

    private static Harness Open()
    {
        var database = new TempDatabase();
        var store = EntryStore.Open(database.FilePath);
        var monitor = new FakeClipboardMonitor();
        var images = new ImageArchive(Path.Combine(Path.GetTempPath(), "shiyu-gating", Guid.NewGuid().ToString("N")));
        var pipeline = new ClipboardPipeline(monitor, store, new TestClock(Noon), new ExclusionPolicy(), images);
        return new Harness
        {
            Database = database,
            Store = store,
            Monitor = monitor,
            Images = images,
            Pipeline = pipeline,
        };
    }

    [Fact]
    public async Task Images_are_not_recorded_when_the_switch_is_off()
    {
        using var harness = Open();
        harness.Pipeline.RecordImages = false;

        harness.Monitor.EmitImage("图 10×10", "Snipaste");
        await harness.Pipeline.Idle;

        Assert.Equal(0, harness.Store.Count());
    }

    [Fact]
    public async Task Files_are_not_recorded_when_the_switch_is_off()
    {
        using var harness = Open();
        harness.Pipeline.RecordFiles = false;

        harness.Monitor.EmitFiles([@"C:\one.txt", @"C:\two.txt"], "explorer");
        await harness.Pipeline.Idle;

        Assert.Equal(0, harness.Store.Count());
    }

    [Fact]
    public async Task Text_records_regardless_of_the_kind_switches()
    {
        using var harness = Open();
        harness.Pipeline.RecordImages = false;
        harness.Pipeline.RecordFiles = false;

        harness.Monitor.Emit("still here", "ZCode");
        await harness.Pipeline.Idle;

        Assert.Equal(1, harness.Store.Count());
    }

    [Fact]
    public async Task The_switches_back_on_record_again()
    {
        using var harness = Open();
        harness.Pipeline.RecordImages = false;

        harness.Pipeline.RecordImages = true;
        harness.Monitor.EmitImage("图 4×4", "Snipaste");
        await harness.Pipeline.Idle;

        Assert.Equal(1, harness.Store.Count());
    }

    [Fact]
    public void Onboarding_defaults_keep_everything_recording_and_run_once()
    {
        var settings = new AppSettings();

        Assert.True(settings.RecordImages);
        Assert.True(settings.RecordFiles);
        Assert.False(settings.OnboardingCompleted);
    }
}
