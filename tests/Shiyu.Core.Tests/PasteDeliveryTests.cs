using Shiyu.Core;
using Shiyu.Core.Tests.Fakes;

namespace Shiyu.Core.Tests;

public sealed class PasteDeliveryTests
{
    private sealed class Destination : IPasteTarget
    {
        public PasteDestination State { get; set; } = PasteDestination.Ready;
        public Action? DuringCheck { get; init; }
        public int Activations { get; private set; }
        public PasteDestination PrepareForPaste()
        {
            Activations++;
            return State;
        }

        public bool CanReceivePaste
        {
            get
            {
                DuringCheck?.Invoke();
                return State == PasteDestination.Ready;
            }
        }
    }

    private readonly FakeCapturePlatform _platform = new();
    private readonly SelectionCapture _capture;

    public PasteDeliveryTests()
    {
        _platform.PutOnClipboard("before");
        _capture = new SelectionCapture(_platform);
    }

    private bool Write(uint expected) => _capture.ClipboardSequence == expected && _platform.WriteClipboardText("chosen");

    [Theory]
    [InlineData(PasteDestination.Unavailable)]
    [InlineData(PasteDestination.Elevated)]
    [InlineData(PasteDestination.Changed)]
    public void A_rejected_target_only_copies_and_explains_why(PasteDestination state)
    {
        var target = new Destination { State = state };
        var result = _capture.PasteTo(target, _capture.ClipboardSequence, Write);
        Assert.Equal(PasteOutcome.CopiedOnly, result.Outcome);
        Assert.Equal(state, result.Destination);
        Assert.Contains("已复制", result.Feedback("正文"));
        Assert.Equal("chosen", _platform.CurrentClipboard);
        Assert.Equal(0, _platform.PasteKeystrokes);
        Assert.Equal(1, target.Activations);
    }

    [Fact]
    public void Losing_the_target_during_a_slow_write_never_reclaims_or_sends_again()
    {
        var target = new Destination();
        var result = _capture.PasteTo(target, _capture.ClipboardSequence, expected =>
        {
            target.State = PasteDestination.Changed;
            return Write(expected);
        });
        Assert.Equal(PasteOutcome.CopiedOnly, result.Outcome);
        Assert.Equal(PasteDestination.Changed, result.Destination);
        Assert.Equal(1, target.Activations);
        Assert.Equal(0, _platform.PasteKeystrokes);
    }

    [Fact]
    public void The_copy_made_while_waiting_for_a_modifier_wins_before_the_write()
    {
        _platform.ModifiersHeldForChecks = 2;
        _platform.UserCopy = (1, "newer");
        var result = _capture.PasteTo(new Destination(), _capture.ClipboardSequence, Write);
        Assert.Equal(PasteOutcome.ClipboardChanged, result.Outcome);
        Assert.Equal("newer", _platform.CurrentClipboard);
        Assert.Empty(_platform.Writes);
        Assert.Equal(0, _platform.PasteKeystrokes);
    }

    [Fact]
    public void A_new_copy_during_the_final_destination_check_must_not_be_sent()
    {
        var target = new Destination { DuringCheck = () => _platform.PutOnClipboard("newer") };
        var result = _capture.PasteTo(target, _capture.ClipboardSequence, Write);
        Assert.Equal(PasteOutcome.ClipboardChanged, result.Outcome);
        Assert.False(result.Copied);
        Assert.Equal("newer", _platform.CurrentClipboard);
        Assert.Equal(0, _platform.PasteKeystrokes);
    }

    [Fact]
    public void An_expired_intent_does_not_even_change_focus()
    {
        var target = new Destination();
        var original = _capture.ClipboardSequence;
        _platform.PutOnClipboard("newer");
        var result = _capture.PasteTo(target, original, Write);
        Assert.Equal(PasteOutcome.ClipboardChanged, result.Outcome);
        Assert.Equal(0, target.Activations);
        Assert.Empty(_platform.Writes);
        Assert.Equal(0, _platform.PasteKeystrokes);
    }

    [Fact]
    public void Capture_restore_rechecks_the_sequence_inside_the_write()
    {
        _platform.AnswersAfterPolls = 1;
        var borrowed = _capture.CaptureDeferRestore()!;
        _platform.BeforeRestore = () => _platform.PutOnClipboard("newer");
        Assert.Equal(CaptureRestore.Superseded, _capture.Restore(borrowed));
        Assert.Empty(_platform.Restores);
        Assert.Equal("newer", _platform.CurrentClipboard);
    }
}
