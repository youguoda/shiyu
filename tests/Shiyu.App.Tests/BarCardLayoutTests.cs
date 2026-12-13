using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Shiyu.Core;
using Shiyu.Windows;

namespace Shiyu.App.Tests;

[Collection(nameof(StaHost))]
public sealed class BarCardLayoutTests(StaHost ui)
{
    // This unshown resource owner must never activate, open a clipboard,
    // wait for modifiers or send input, even on a test failure.
    private sealed class NoInput : IHistoryClipboard, ICapturePlatform
    {
        public uint SequenceNumber() => throw new InvalidOperationException();
        public uint ClipboardSequenceNumber() => throw new InvalidOperationException();
        public string? ReadClipboardText() => throw new InvalidOperationException();
        public bool WriteClipboardText(string? text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public ClipboardBackup? Backup() => throw new InvalidOperationException();
        public bool Restore(ClipboardBackup backup, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool OwnsClipboard() => throw new InvalidOperationException();
        public void SendCopyKeystroke() => throw new InvalidOperationException();
        public void SendPasteKeystroke() => throw new InvalidOperationException();
        public bool ModifiersHeld() => throw new InvalidOperationException();
        public void Wait(TimeSpan duration) => throw new InvalidOperationException();
        public bool SetText(string text, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetRich(string text, string? html, string? rtf, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetImage(byte[] png, uint? expectedSequence = null) => throw new InvalidOperationException();
        public bool SetFiles(IReadOnlyList<string> paths, uint? expectedSequence = null) => throw new InvalidOperationException();
    }

    private Task WithTemplate(Action<DataTemplate> measure) => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var io = new NoInput();
        var bar = new BarWindow(store, new AppIconCache(store), io, new SelectionCapture(io), new(), new FileTypeIcons());
        try
        {
            var template = Assert.IsType<DataTemplate>(bar.Resources["CardTemplate"]);
            measure(template);
            Assert.Equal(IntPtr.Zero, new WindowInteropHelper(bar).Handle);
            Assert.False(bar.IsVisible);
            Assert.Equal(0, store.Count());
        }
        finally { bar.Close(); }
    });

    [Theory]
    [InlineData(ContentFontSize.Smaller, 14, 24)]
    [InlineData(ContentFontSize.Small, 16, 28)]
    [InlineData(ContentFontSize.Standard, 18, 31)]
    [InlineData(ContentFontSize.Large, 20, 34)]
    [InlineData(ContentFontSize.Larger, 22, 38)]
    public Task The_actual_card_template_stops_at_whole_lines(ContentFontSize size, int font, int height) =>
        WithTemplate(template =>
        {
            ThemeManager.ApplyContentSize(size, DesignTokens.Light);
            var longText = new string('字', 500);
            var presenter = new ContentPresenter { ContentTemplate = template };
            foreach (var lines in new[] { 1, 4, 20 })
            {
                var card = new BarCard { Text = longText, Face = longText, TextLines = lines };
                presenter.Content = card;
                StaHost.Layout(presenter, 260);
                var body = Assert.Single(StaHost.Visuals<EntryBodyText>(presenter));
                Assert.Equal(font, body.FontSize);
                Assert.Equal(height, body.LineHeight);
                Assert.Equal(height * lines, body.MaxHeight);
                Assert.Equal(height * lines, body.ActualHeight, 1);
                Assert.Equal(TextTrimming.CharacterEllipsis, body.TextTrimming);
                card.Face = "短";
                StaHost.Layout(presenter, 260);
                Assert.Equal(height, body.ActualHeight, 1);
                Assert.Equal(longText, card.Text);
            }
        });

    [Theory]
    [InlineData(40)]
    [InlineData(120)]
    [InlineData(400)]
    public Task Reusing_a_presenter_replaces_the_body_without_leaking_an_image_or_text(int height) =>
        WithTemplate(template =>
        {
            var presenter = new ContentPresenter { ContentTemplate = template };
            var text = new BarCard { Text = "word", Face = "word", TextLines = 2 };
            presenter.Content = text;
            StaHost.Layout(presenter, 300);
            Assert.Single(StaHost.Visuals<EntryBodyText>(presenter));
            presenter.Content = new BarCard { Kind = EntryKind.Image, Text = "picture", ImageHeight = height };
            StaHost.Layout(presenter, 300);
            Assert.Empty(StaHost.Visuals<EntryBodyText>(presenter));
            var imageBody = Assert.Single(StaHost.Visuals<Border>(presenter), b => b.Name == "ImageBody");
            Assert.Equal(height, imageBody.ActualHeight, 1);
            Assert.Equal(BitmapScalingMode.HighQuality, RenderOptions.GetBitmapScalingMode(imageBody.Child));
            presenter.Content = text;
            StaHost.Layout(presenter, 300);
            Assert.DoesNotContain(StaHost.Visuals<Border>(presenter), b => b.Name == "ImageBody");
            Assert.Equal("word", Assert.Single(StaHost.Visuals<EntryBodyText>(presenter)).Text);
        });

    [Fact]
    public Task An_ordinary_card_does_not_build_six_invisible_marks() => WithTemplate(template =>
    {
        var card = new BarCard { Text = "sample", Face = "sample", TextLines = 1 };
        var host = new ContentPresenter { Content = card, ContentTemplate = template };
        StaHost.Layout(host, 300);
        Assert.DoesNotContain(StaHost.Visuals<TextBlock>(host), t => t.Text is "译" or "文" or "已置顶" or "\uE735" or "\uE72E");

        string[] Marks()
        {
            StaHost.Layout(host, 300);
            return StaHost.Visuals<TextBlock>(host).Where(t => t.Visibility == Visibility.Visible
                && t.Text is "译" or "文" or "已置顶" or "\uE735" or "\uE72E" or "drawer").Select(t => t.Text).ToArray();
        }
        var height = host.ActualHeight;
        card.ApplyProtection(new AppSettings { ProtectEntries = true, ProtectFavorites = true });
        card.Favorite = true;
        Assert.Equal(["\uE72E", "\uE735"], Marks());
        card.GroupBadge = "drawer";
        card.Favorite = false;
        Assert.Equal(["drawer"], Marks());
        card.GroupBadge = null;
        Assert.Empty(Marks());
        host.Content = new BarCard { Text = "second", Face = "second", TextLines = 1, IsPinned = true,
            HasOcrText = true, IsTranslation = true };
        Assert.Equal(["译", "文", "已置顶"], Marks());
        host.Content = card;
        Assert.Empty(Marks());
        Assert.Equal(height, host.ActualHeight);
    });

    [Fact]
    public Task Key_and_hover_visuals_are_materialized_only_on_demand() => WithTemplate(template =>
    {
        var card = new BarCard { Text = "test", Face = "test", RowKeyText = "3", TextLines = 1 };
        var host = new ContentPresenter { Content = card, ContentTemplate = template };
        StaHost.Layout(host, 300);
        var badge = Assert.Single(StaHost.Visuals<RowKeyBadge>(host));
        var tray = Assert.Single(StaHost.Visuals<ActionTray>(host));
        tray.Configure(card, ["favorite", "delete"]);
        tray.ShowHints(false);
        tray.Reset();
        Assert.Empty(tray.Children);
        Assert.Null(badge.Child);
        var height = host.ActualHeight;
        badge.Visibility = Visibility.Visible;
        tray.ShowHints(true);
        tray.Open();
        StaHost.Layout(host, 300);
        Assert.Equal("3", Assert.IsType<TextBlock>(badge.Child).Text);
        Assert.Equal(2, StaHost.Visuals<Button>(tray).Count());
        Assert.Equal(height, host.ActualHeight);
        tray.DetachCard();
        tray.Open();
        Assert.Empty(StaHost.Visuals<Button>(tray));
        Assert.False(tray.IsHitTestVisible);
    });

    [Theory]
    [InlineData(132)]
    [InlineData(260)]
    [InlineData(520)]
    public Task Pin_height_uses_only_the_space_left_after_the_header_and_footer(int available) => ui.Run(() =>
    {
        var content = new Border { Height = 800 };
        var pins = new PinnedSection { ShareSpace = true, Child = content };
        void Check(double expected)
        {
            pins.Measure(new Size(360, available));
            Assert.Equal(expected, pins.DesiredSize.Height);
        }
        Check(available / 2d);
        pins.ShareSpace = false;
        Check(available);
        pins.ShareSpace = true;
        content.Height = 40;
        Check(40);
    });
}
