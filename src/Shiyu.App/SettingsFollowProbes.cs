#if DEBUG
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Shiyu.Core;

namespace Shiyu.App;

public partial class SettingsWindow
{
    private async Task ProbeSettingsFollow(StringBuilder log)
    {
        if (Shell is not { IsProbe: true, Clipboard: null }
            || DebugOverrides.ProbeDirectory is not { } root
            || !DataLocation.Same(root, Path.GetDirectoryName(AppPaths.SettingsFile)!)) return;
        void Check(string name, bool ok) => log.AppendLine($"follow|{name}={ok}");
        void External(Func<AppSettings, AppSettings> change) => _store.Update(change, AppPaths.SettingsFile);
        var writes = 0;
        void Count(AppSettings _) => writes++;
        _store.Changed += Count;
        try
        {
            JumpToItem("service.target-language");
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var picker = _choices["service.target-language"];
            External(s => s with { TargetLanguage = "Italian" });
            Check("language", picker.SelectedItem is ComboBoxItem { Content: "Italian" } && writes == 1);
            picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(b => Equals(b.Content, "英语"));
            picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().FirstOrDefault(b => Equals(b.Content, "Italian"));
            Check("reselect", _store.Current.TargetLanguage == "Italian" && writes == 3);

            JumpToItem("exclusions");
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var row = _rows["exclusions"];
            var toggle = Descendants(row).OfType<ToggleButton>().Single(b => b.Content is string label && label.StartsWith("高级规则"));
            toggle.IsChecked = true;
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var patterns = Descendants(row).OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "内容正则，一行一条");
            var appRule = new StoredExclusionRule(ExclusionRuleKind.SourceApp, "imported-app");
            var imported = new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^imported-");
            var extra = new StoredExclusionRule(ExclusionRuleKind.ContentPattern, "^extra-");
            bool HasChip() => Descendants(row).OfType<TextBlock>().Any(t => t.Text == appRule.Value);
            var before = writes;
            External(s => s with { ExclusionRules = [appRule, imported], BarActions = ["pin", "copy"] });
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check("rules", HasChip() && patterns.Text == imported.Value && writes == before + 1);
            patterns.Text += "\r\n" + extra.Value;
            patterns.RaiseEvent(new RoutedEventArgs(LostFocusEvent));
            Check("editRules", _store.Current.ExclusionRules.SequenceEqual([appRule, imported, extra])
                && Shell.Exclusions.Excludes(new("text", appRule.Value, false))
                && Shell.Exclusions.Excludes(new("extra-text", "other", false)));
            before = writes;
            toggle.IsChecked = false;
            Check("noReplay", writes == before);

            // One update arrives while the user has a pending regex draft.
            toggle.IsChecked = true;
            patterns.Text += "\r\n^draft-";
            External(s => s with { ExclusionRules = [appRule, new(ExclusionRuleKind.ContentPattern, "^later-")] });
            Check("draft", patterns.Text.Contains("^draft-"));
            patterns.RaiseEvent(new RoutedEventArgs(LostFocusEvent));
            var effective = _store.Current.BuildExclusionPolicy();
            Check("rebase", effective.Excludes(new("later-value", "other", false))
                && effective.Excludes(new("draft-value", "other", false))
                && !effective.Excludes(new("imported-value", "other", false)) && HasChip());
            var delete = Descendants(row).OfType<Button>().FirstOrDefault(b => Equals(b.ToolTip, "移除这条排除"));
            using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                delete?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("ruleFailure", delete is not null && HasChip() && _store.Current.ExclusionRules.Contains(appRule));

            JumpToItem("bar.actions");
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            IEnumerable<Border> Rows() => Descendants(_rows["bar.actions"]).OfType<Border>().Where(b => b.Tag is string id && HoverActions.All.Contains(id));
            CheckBox Box(string id) => Descendants(Rows().Single(r => Equals(r.Tag, id))).OfType<CheckBox>().Single();
            IEnumerable<string> Enabled() => Rows().Select(r => (string)r.Tag).Where(id => Box(id).IsChecked == true);
            Check("actions", Enabled().SequenceEqual(["pin", "copy"]));
            Box("copy").IsChecked = false;
            Check("editActions", _store.Current.BarActions.SequenceEqual(["pin"]));
            before = writes;
            if (Box("pin").IsEnabled) Box("pin").IsChecked = false;
            Check("lastAction", Enabled().SequenceEqual(["pin"]) && writes == before);
            External(s => s with { BarActions = ["copy", "delete", "pin"] });
            using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                Box("copy").IsChecked = false;
            Check("actionFailure", Enabled().SequenceEqual(["copy", "delete", "pin"])
                && Enabled().SequenceEqual(_store.Current.BarActions));
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            _actionsList!.ProbeMove("copy", "pin");
            Check("moveDown", Enabled().SequenceEqual(["delete", "pin", "copy"])
                && Enabled().SequenceEqual(SettingsStore.ReadForStartup(AppPaths.SettingsFile).Store!.Current.BarActions));
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            _actionsList.ProbeMove("copy", "delete");
            Check("moveUp", Enabled().SequenceEqual(["copy", "delete", "pin"])
                && Enabled().SequenceEqual(SettingsStore.ReadForStartup(AppPaths.SettingsFile).Store!.Current.BarActions));
            var stale = Box("copy");
            External(s => s with { BarActions = ["note", "pin"] });
            before = writes;
            stale.IsChecked = false;
            Check("retired", writes == before && Enabled().SequenceEqual(["note", "pin"]));

            JumpToItem("bar.text-lines");
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var number = _textBoxes["bar.text-lines"];
            var initial = _store.Current.BarTextLines;
            var wanted = initial == 8 ? 9 : 8;
            before = writes;
            void Submit() => number.RaiseEvent(new RoutedEventArgs(LostFocusEvent));
            Submit();
            Check("numberIdle", number.IsVisible && writes == before);
            number.Text = wanted.ToString();
            External(s => s with { RecordFiles = !s.RecordFiles });
            Check("numberDraft", number.Text == wanted.ToString() && _store.Current.BarTextLines == initial);
            number.Text = wanted.ToString();
            before = writes;
            using (File.Open(AppPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read)) Submit();
            Check("numberRefused", number.Text == wanted.ToString() && writes == before
                && _store.Current.BarTextLines == initial);
            Submit();
            Submit();
            Check("numberOnce", writes == before + 1 && _store.Current.BarTextLines == wanted);
            before = writes;
            number.Text = "21";
            Submit();
            Check("numberRange", _store.Current.BarTextLines == wanted && writes == before);
            number.Text = "oops";
            Submit();
            Check("numberReset", number.Text == wanted.ToString() && writes == before);
            External(s => s with { BarTextLines = initial });
            Check("numberFollow", number.Text == initial.ToString() && _store.Current.BarTextLines == initial);
        }
        finally { _store.Changed -= Count; }
    }
}

internal sealed partial class ActionsListCard
{
    // Drive the production hit-test and commit without capturing the mouse.
    internal void ProbeMove(string from, string to)
    {
        Border RowById(string id) => _list.Children.OfType<Border>().Single(row => Equals(row.Tag, id));
        var target = RowById(to);
        if (!target.IsVisible || target.ActualHeight <= 0) throw new InvalidOperationException();
        MoveRow(RowById(from), target.TranslatePoint(new Point(0, target.ActualHeight / 2), _list).Y);
        Save();
    }
}
#endif
