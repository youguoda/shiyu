using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Shiyu.Core;

namespace Shiyu.App.Tests;

/// <summary>
/// Regressions for appa04-F001 (prompt-template rows captured stale PromptTemplate
/// and the shape key only looked at the 36-char preview) and appa02-F001 (the
/// Library-opened GroupManagerWindow never subscribed to DataSettingsRequested).
/// </summary>
[Collection(nameof(StaHost))]
public sealed class TemplateGroupSlopRegressionTests(StaHost ui)
{
    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject node)
            {
                continue;
            }

            if (node is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(node))
            {
                yield return nested;
            }
        }
    }

    private static Button ActionButton(PromptTemplatesCard card, string accessibleName) =>
        Descendants<Button>(card.Element).Single(button =>
            AutomationProperties.GetName(button) == accessibleName);

    private static TextBox EditorBox(PromptTemplatesCard card, string accessibleName) =>
        Descendants<TextBox>(card.Element).Single(box =>
            AutomationProperties.GetName(box) == accessibleName);

    private static Button SaveButton(PromptTemplatesCard card) =>
        Descendants<Button>(card.Element).Single(button => Equals(button.Content, "保存"));

    /// <summary>Shows a real window far offscreen so Owner/Close behave normally without bothering the desktop.</summary>
    private static void ShowOffscreen(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000;
        window.Top = -32000;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
    }

    /// <summary>Stands in for SettingsStore + SettingsWindow.OnSettingsChanged: commits, then broadcasts.</summary>
    private sealed class CardHarness
    {
        public AppSettings Current { get; private set; }
        public PromptTemplatesCard Card { get; }

        public CardHarness(AppSettings baseline)
        {
            PromptTemplatesCard? card = null;
            Current = baseline;
            card = new PromptTemplatesCard(baseline, () => Current, change =>
            {
                var next = change(Current);
                if (ReferenceEquals(next, Current))
                {
                    return false;
                }

                Current = next;
                card!.Refresh(Current);
                return true;
            });
            Card = card;
            StaHost.Layout(Card.Element, 520);
        }
    }

    [Fact]
    public Task Tail_only_prompt_edit_is_opened_on_the_next_edit_and_not_reverted() => ui.Run(() =>
    {
        // The preview is the first 36 characters; the changing tail sits past it.
        var head = new string('甲', 40);
        const string id = "custom-polish";
        const string tail = "旧尾巴";
        var harness = new CardHarness(new AppSettings
        {
            PromptTemplates = [new StoredPromptTemplate(id, "润色", head + tail)],
        });
        var card = harness.Card;

        Click(ActionButton(card, "编辑「润色」"));
        var promptBox = EditorBox(card, "提示词");
        var nameBox = EditorBox(card, "模板名字");
        Assert.Equal(head + tail, promptBox.Text);
        Assert.Equal("润色", nameBox.Text);

        promptBox.Text = head + "新尾巴";
        Click(SaveButton(card));
        Assert.Equal(head + "新尾巴", Assert.Single(harness.Current.PromptTemplates!).Prompt);

        // The row must have been rebuilt for the changed content, and the next
        // Edit must read the saved tail instead of the stale captured template.
        Click(ActionButton(card, "编辑「润色」"));
        Assert.Equal(head + "新尾巴", promptBox.Text);

        // Saving the editor unchanged must keep the saved tail (no stale overwrite).
        Click(SaveButton(card));
        Assert.Equal(head + "新尾巴", Assert.Single(harness.Current.PromptTemplates!).Prompt);
    });

    [Fact]
    public Task Refresh_with_unchanged_templates_keeps_row_controls() => ui.Run(() =>
    {
        const string id = "custom-keep";
        var baseline = new AppSettings
        {
            PromptTemplates = [new StoredPromptTemplate(id, "润色", "改写这段文字")],
        };
        var harness = new CardHarness(baseline);

        var editBefore = ActionButton(harness.Card, "编辑「润色」");
        harness.Card.Refresh(baseline with { DefaultPromptTemplateId = id });
        harness.Card.Refresh(baseline with { TemplateCycle = [PromptTemplate.StandardId, id] });

        Assert.Same(editBefore, ActionButton(harness.Card, "编辑「润色」"));
    });

    [Fact]
    public Task Tail_only_change_rebuilds_rows_while_unchanged_settings_do_not() => ui.Run(() =>
    {
        var head = new string('甲', 40);
        const string id = "custom-tail";
        var harness = new CardHarness(new AppSettings
        {
            PromptTemplates = [new StoredPromptTemplate(id, "润色", head + "旧尾巴")],
        });
        var before = ActionButton(harness.Card, "编辑「润色」");

        // Same preview, different tail: the row must rebuild so names/hints follow the content.
        var changed = harness.Current with
        {
            PromptTemplates = [new StoredPromptTemplate(id, "润色", head + "新尾巴")],
        };
        harness.Card.Refresh(changed);
        var after = ActionButton(harness.Card, "编辑「润色」");
        Assert.NotSame(before, after);

        // Only the switches changed (same templates): rows stay in place.
        harness.Card.Refresh(changed with { DefaultPromptTemplateId = id });
        Assert.Same(after, ActionButton(harness.Card, "编辑「润色」"));
    });

    [Fact]
    public Task Built_in_rows_duplicate_the_latest_builtin_and_custom_rows_stay_ordered() => ui.Run(() =>
    {
        const string id = "custom-order";
        var baseline = new AppSettings
        {
            PromptTemplates =
            [
                new StoredPromptTemplate(id, "润色", "改写这段文字"),
                new StoredPromptTemplate("custom-second", "文言文", "改成文言文"),
            ],
        };
        var harness = new CardHarness(baseline);

        Assert.Equal(PromptTemplates.BuiltIn.Count, Descendants<Button>(harness.Card.Element)
            .Count(button => AutomationProperties.GetName(button).EndsWith("为自建模板", StringComparison.Ordinal)));
        Assert.DoesNotContain(Descendants<Button>(harness.Card.Element),
            button => AutomationProperties.GetName(button) == "编辑「标准」");

        Click(ActionButton(harness.Card, "复制「口语」为自建模板"));
        var copy = Assert.Single(harness.Current.PromptTemplates!,
            stored => stored.Id != id && stored.Id != "custom-second");
        Assert.Equal("口语副本", copy.Name);
        Assert.Equal(TranslationPrompt.TextOf(PromptTemplates.Colloquial), copy.Prompt);

        // Reordering the stored custom templates is reflected in row order once refreshed.
        var reversed = harness.Current with
        {
            PromptTemplates = [.. harness.Current.PromptTemplates!.Reverse()],
        };
        harness.Card.Refresh(reversed);
        var edits = Descendants<Button>(harness.Card.Element)
            .Select(button => AutomationProperties.GetName(button))
            .Where(name => name is not null && name.StartsWith("编辑「", StringComparison.Ordinal) && name.EndsWith("」", StringComparison.Ordinal))
            .Select(name => name!)
            .ToArray();
        Assert.Equal(["编辑「口语副本」", "编辑「文言文」", "编辑「润色」"], edits);
    });

    [Fact]
    public Task Library_group_manager_settings_link_deep_links_to_store_protect_and_unsubscribes_on_close() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var requested = new List<string>();
        var manager = LibraryWindow.WireGroupManagerSettings(
            new GroupManagerWindow(store), requested.Add);
        ShowOffscreen(manager);

        var link = Descendants<Button>((DependencyObject)manager.Content)
            .Single(button => Equals(button.Content, "删除保护与备份在设置中调整…"));

        Click(link);
        Assert.Equal(["store.protect"], requested);

        manager.Close();
        Click(link);
        Assert.Equal(["store.protect"], requested);
    });

    [Fact]
    public Task Library_creates_its_group_manager_with_owner_and_settings_deep_link() => ui.Run(() =>
    {
        using var store = EntryStore.Open(":memory:");
        var requested = new List<string>();
        var images = new ImageArchive(Path.Combine(Path.GetTempPath(), "shiyu-slug-test-" + Guid.NewGuid().ToString("N")));
        var library = new LibraryWindow(
            store, null!, images, _ => throw new InvalidOperationException(),
            new AppIconCache(store), () => new AppSettings())
        {
            OpenSettingsAt = requested.Add,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        ShowOffscreen(library);
        try
        {
            var manager = library.CreateGroupManagerWindow();
            ShowOffscreen(manager);
            try
            {
                Assert.Same(library, manager.Owner);
                Click(Descendants<Button>((DependencyObject)manager.Content)
                    .Single(button => Equals(button.Content, "删除保护与备份在设置中调整…")));
                Assert.Equal(["store.protect"], requested);
            }
            finally
            {
                manager.Close();
            }
        }
        finally
        {
            library.Close();
        }
    });
}
