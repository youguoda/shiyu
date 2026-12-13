# Shiyu 拾语

[![CI](https://github.com/youguoda/shiyu/actions/workflows/ci.yml/badge.svg)](https://github.com/youguoda/shiyu/actions/workflows/ci.yml)

[简体中文](README.md) | **English**

A clipboard history and translation tool that lives in the Windows 11 tray. **Its interface is in Chinese only for now**; this README gives each Chinese label next to its English name so you can find your way around.

> A fish trap is for catching fish; once you have the fish, you can forget the trap. Words are for catching meaning; once you have the meaning, you can forget the words.
>
> — Zhuangzi, "External Things"

You copy dozens of times a day: a sentence, a link, an error message, a screenshot, half a paragraph of English you didn't quite follow. Yet the clipboard remembers only the last one; each copy pushes the one before it into the river. Heraclitus said you cannot step into the same river twice. The clipboard's river has no bank to step back onto.

The name **Shiyu (拾语)** is the two things it does:

- **拾 (*shí*), to pick up**: it picks up every piece of text you copy, keeps them in order, and puts them within reach of your cursor when you need them;
- **语 (*yǔ*), language**: it turns the foreign text in front of you into words you can read, and turns what you want to say into words others can read.

Old China praised a well-ordered land with the saying *dào bù shí yí*: "no one picks up what was dropped on the road." On the road of your clipboard, Shiyu does the opposite. It picks up everything, but only what you dropped, and it keeps it only on your own computer.

It holds to one plain rule: **record greedily, interrupt sparingly.** Record every copy; interrupt only when it can't be helped. Laozi wrote: "Cut doors and windows to make a room; it is the empty space inside that makes the room of use." Most of the time Shiyu is out of sight: the bar closes once you've pasted, the translation panel never takes your cursor, and the 译 badge stays off unless you turn it on. Its usefulness lives in that emptiness.

**[Download the latest release](https://github.com/youguoda/shiyu/releases/latest)** · [Quick start](#quick-start) · [Layer by layer](#layer-by-layer) · [Ways of thinking](#ways-of-thinking) · [Combos](#combos) · [Manual](#manual) · [Coda](#coda)

> **Note:** Shiyu's interface is in Chinese only. It is designed around Chinese as your own language: by default it translates foreign text into Chinese, and its reverse input box turns your Chinese into English. Below, settings and buttons are named in English, followed by their Chinese labels in brackets so you can find them.

## Quick start

1. Download `shiyu-win-x64-setup.exe` from [Releases](https://github.com/youguoda/shiyu/releases/latest) and install it. On first launch, find a meeting number in three local samples or click 「开始使用」 to skip. The exercise doesn't touch your clipboard or save queries. The tray icon may be under the "^" at the right of the taskbar.
2. Copy a few things, then press **`Win+Alt+V`** in any text box: the bar appears beside your cursor. `↑` `↓` to choose, `Enter` to paste.
3. Select some foreign text and press **`Win+Alt+Z`**. Choose a translation service if prompted. The free engine needs no account or key and sends the original to Microsoft Bing, with Tencent TranSmart as fallback.
4. In a chat box, press **`Win+Alt+Q`**: type Chinese, get English, and press `Enter` to paste it back.

To practice again, go to Settings → About → 「重看教学」. The translation example is prewritten and offline. Replaying the guide doesn't change your settings. Use `Ctrl+F` or the magnifier in a narrow Settings window, then ↑ ↓ and `Enter` to jump to a setting without changing it.

## Layer by layer

From the layer that needs no setup at all, down to the layer that needs a large language model.

### Layer 1 · Remember: no copy left behind

> Doing nothing, yet nothing is left undone. — Laozi

You don't need to do anything. Shiyu watches the clipboard from the tray and records every copy:

- text, links, file paths, formatted HTML / RTF text, images, files and folders;
- the source app and the time of each copy; image thumbnails are kept forever, full-size images for 30 days by default;
- offline, or with no translation set up, recording goes on: this layer depends on no service.

What it does not record matters just as much:

- 11 common password managers, including KeePass, Bitwarden and 1Password, are excluded by default;
- when the copying app marks its content "do not record", Shiyu obeys;
- you can add your own exclusion rules, by source app, or by content with a regular expression that starts with `re:`.

In Settings → Recording and privacy → Test exclusion rules (「试算排除规则」), type an app name or some sample text to check the active rules. The check runs locally, does not read the clipboard and does not save or send your sample. Closing the section or switching pages clears the fields. Use fictitious examples.

Light while resident: turn on Lightweight mode (「轻量模式」) and Shiyu releases UI resources and trims its memory while the bar is hidden; recording continues. For a smaller footprint still, turn off Hardware acceleration (「硬件加速」, under Settings → General → Performance → More) and the UI is drawn by the CPU instead (takes effect after restarting Shiyu).

### Layer 2 · Retrieve: the quick bar and the full history

Recording is for getting things back. Shiyu has two ways in, one quick and one complete, each with its own job.

**The bar** (`Win+Alt+V`) handles the dozens of quick grabs a day:

- it appears beside your text cursor; type to search, use `↑` `↓` to choose, then `Enter` to paste with formatting or `Ctrl+Enter` for plain text;
- `1`–`9` and `0` paste items 1–10 directly, with pinned items first. Click the search field or press `Ctrl+F` to search for a number; `Ctrl` + number still picks a row;
- hold `Space` to preview the full content; hold `Ctrl` and every action shows its key;
- in an image preview, scroll to zoom and drag to pan. One notch up multiplies the zoom by 1.25, one down by 0.8. High-resolution wheels support smaller adjustments. Double-click to collapse the preview to a square, then double-click again for 1:1. Long screenshots load visible detail when you stop moving. If the original is gone or the view exceeds the memory budget, the thumbnail or overview remains available;
- hover over a card and an action tray appears: copy, paste, paste as plain text, open, locate, pin, favorite, note, group, delete. You choose which ones appear, and in what order, in Settings;
- `Esc` backs out one layer at a time; the bar closes after you paste, or stays put if you click the pin in its top-right corner (pinned bar, 「常驻钉住」);
- if your hands are used to `Win+V`, you can let `Win+V` open it too (off by default; Windows gets the key back when Shiyu exits).

**The History window** (「历史」; from the tray menu, the brand button on the bar, or a hotkey you assign) is the complete collection, for browsing at leisure: full search, filters by type, date and subtype, favorites, pins, tags, groups, notes, use counts, and bulk actions. Favorite and pinned items are **protected from deletion**: automatic cleanup skips them, and bulk deletes leave them alone.

Both windows match space-separated words across the same item's text, note, recognized image text and source app (at least two characters for the app). Wrap a phrase in double quotes to keep it together. Multiline queries and queries longer than eight words are treated as one phrase. Pinned items stay first, followed by exact text matches, then other matches in reverse chronological order.

### Layer 3 · Understand: foreign text into your own words

> The limits of my language mean the limits of my world. — Ludwig Wittgenstein, *Tractatus Logico-Philosophicus*

Three roads lead to the translation panel, each for its own moment:

| Way in | When to use it |
| --- | --- |
| Translate selection `Win+Alt+Z` | You hit something you can't read: select it and translate |
| Translate clipboard `Win+Alt+X` | You already copied it; or the badge didn't show when it should have, and you insist |
| The 译 badge (「翻译徽标」, off by default) | Once it's on, a small 译 appears by your cursor when you copy foreign text, and translates only when clicked; it can also appear after you drag-select text |

The translation panel:

- the translation appears as it streams in; the panel **never takes focus**, so whatever you selected in the other app stays selected;
- a single English word comes with a **dictionary card**: Chinese definitions, phonetic transcription and exam tags (from 中考 to the GRE), and you can hear the word read aloud. About 42,000 common words are built in, so they come up instantly even offline, and looking up "went" gives you "go"; when online, English example sentences are added. Rarer words are still looked up online;
- switch to a sentence-by-sentence view (「逐句」), have the translation read aloud, or flip the direction with one click;
- if you select Chinese while your target language is also Chinese, Shiyu recognizes the "echo" and translates it into English instead;
- keep a useful translation with Save to history (「存入历史」): it goes into your clipboard history, linked to the original;
- when logging is enabled, find completed translations on the 翻译记录 page in History (cleared automatically after 30 days by default).

**Want to reuse a translation?** Click 「收藏表达」 after the panel or reverse input finishes translating, or expand a log entry and click 「收藏这对表达」. This saves a snapshot of the original and the translation as one favorite. Ordinary favorites, auto-copy and Save to history don't create pairs.

- Search either side in the bar or History. For example, search for 「已复现」, then press `Enter` in the bar to paste `Reproduced. Do not deploy v2.1.` To copy the original instead, right-click and choose 「复制表达原文」.
- In History, choose 「编辑双语表达…」 to edit either side or mark a term. 「移除配对」 removes the snapshot and the term marker but keeps the translation and its favorite status. Delete the history entry to remove both sides. Clearing the log or deleting the original source entry does not erase the snapshot.
- The usual favorite protection settings apply. Backups, CSV and Markdown exports include both sides; check them before sharing. Version 0.18.5 can import the ordinary entries from a new backup but cannot restore pairs or term markers.

**Studying vocabulary?** Star a dictionary card, then open History → 翻译记录 → 生词. Export the selected rows, all search matches (including those beyond the 1,000 displayed), or the whole vocabulary list. Only the newest entry per headword within that scope is exported. The CSV works with Anki. Clearing the log and automatic cleanup keep starred words. To delete one, select it in 生词 and delete it there.

### Layer 4 · Speak: send your words out

> In language it is simply required that it convey the meaning. — Confucius, *Analects* (tr. James Legge)

Reading turns inward; writing turns outward. The **reverse input box** (`Win+Alt+Q`) opens beside the text box you're typing in:

- type Chinese; when your hands pause, the English appears; press `Enter` or click the `↵` at the bottom to paste it back where you were;
- `Tab` flips the direction, `Shift+Enter` starts a new line; while your input method is still choosing characters, `Enter` belongs to the input method;
- after pasting, Shiyu tries to restore the original clipboard unless Auto-copy translation (「自动复制译文」) is on. A newer copy takes priority.

**For offline lookup**, press `Ctrl+F` or click the magnifying glass **before typing**. Regular input starts translating after a pause. Local lookup searches saved pairs and highlights matching terms without calling a model or replacing text. Select with ↑ ↓, press `Enter` to copy the translation without pasting, or `Esc` to return to your draft.

The bar, Paste All and reverse input check the destination before pasting. If the original window is gone, has higher privileges, or has lost focus to another app, Shiyu offers manual paste instead. If you copy something else while reverse input is waiting for a translation after `Enter`, it will not paste automatically. Review the result and press `Enter` again to retry.

**Prompt templates** decide how the text is handled, in both the panel and the reverse input box (they take effect only with an LLM on your own key):

- **Standard / Casual / Formal** (「标准 / 口语 / 正式」): translation, in a different register;
- **Prompt polish** (「提示词优化」): turns a rough requirement into a prompt for an AI coding assistant;
- **Your own templates**: write your own prompt to polish the text, turn it into an email, render it in classical Chinese, or anything else you like.

Switch templates with a click in the box, or cycle through them with `Ctrl+E`. Rewrite templates start only when you press `Enter`, stop when they're done so you can review the result, and paste on the next `Enter`.

### Layer 5 · Think: let a model organize for you (own key required)

> Learning without thought is labour lost; thought without learning is perilous. — Confucius, *Analects* (tr. James Legge)

Connect your own large language model, and the items you select in the History window can be:

- **summarized** or **rewritten**;
- **merged into a note**: select several, and you have a collection basket;
- **tagged by suggestion**: only entries included in the request can receive a tag. Changing the selection disables the suggestions until you reselect the original entries;
- **translated in bulk** in selection order. Stopping keeps completed translations. Retrying selects just the failed items for a new review.

Check the destination, model and counts before choosing **Confirm send** (「确认发送」). Press `Esc` to cancel. Only selected text is included, with no notes, images, file entries or surrounding history. Bulk translation also skips linked translations. Changes to the selection, destination or exclusion rules require a new review.

If you stop a summary, rewrite or note, or the stream breaks, the partial answer remains available for copying or editing. It cannot be saved as a finished answer.

Chinese words get dictionary cards too, written by the model.

**No history items go to the model until you confirm.** A batch sends its approved items one at a time.

**Edit and explain** (「编辑 / 解释」) opens an independent draft. Select text in a translation, a sentence pair, reverse input, a pinned text preview, the translation log or a history answer. In an expanded log entry, drag over the translation to select text, or drag the header or original to take the whole entry. Whole translations retain their Markdown when copied or edited.

`Ctrl+Enter` explains the selection or, if nothing is selected, the current page. A whitespace-only selection never sends the page. Changing the model or endpoint requires confirmation. Select text in an answer to ask again. `Alt+←` restores the previous draft, selection and reading position without sending anything. `Esc` stops generation; partial answers are marked incomplete.

### Layer 6 · Guard: boundaries are trust

> There is nothing more visible than what is secret, and nothing more manifest than what is minute. Therefore the superior man is watchful over himself, when he is alone. — *The Doctrine of the Mean* (tr. James Legge)

You learn a tool's character when no one is watching.

- **Pause recording** from the tray for 15 minutes, an hour, or until you resume it. The bar, History and Settings show when recording will resume. Existing entries stay searchable. Copies made during the pause are not recorded later and will not show a translation badge. Restarting resumes recording. Explicit translation requests can still go online.
- **Clipboard history is local by default** (`%LOCALAPPDATA%\Shiyu`). Shiyu does not sync it. Shiyu warns about known sync folders such as OneDrive: the history database is not encrypted and relies on Windows account isolation (see [ADR-0007](docs/adr/0007-history-entry-and-data-safety.md), in Chinese).
- **Switching folders does not move your data.** Settings → General → Data location (「数据位置」) shows the active folder and any change pending restart. Choose an existing Shiyu library or an empty folder and confirm. You can cancel the switch before restarting. To migrate history, export a backup first and import it after restarting in the new folder. Overwrite restores keep this machine's data location and scheduled backup settings.
- **If the library cannot be opened**, recording stays off. Reconnect the original drive and retry (「重试启动」), or return to the previous library (「返回上一个库」) while a switch is pending. If you deliberately changed the drive letter or replaced the database, reselect the folder containing `history.db` (「选择已有库…」). Exiting leaves the pending switch in place.
- **If settings cannot be read**, Shiyu leaves the file in place and stops before opening a library or recording anything. Release the file lock or repair `settings.json` at the displayed path, then choose OK to retry. If you have a known-good copy from this PC, keep a copy of the damaged file before replacing it. Do not rename a `.shiyubk` archive to `settings.json`.
- **Translations and AI actions send the text you choose.** The free engine sends it to Microsoft Bing Translator's web endpoint, falling back to Tencent TranSmart when Bing is unavailable (no account needed; these are web endpoints rather than official APIs, and may change or be rate-limited at any time). With your own key, it goes straight to the provider you configured. The editor sends only the selected text, or the current page if nothing is selected, when you explicitly ask for an explanation.
- **No telemetry**, and no usage statistics of any kind. Besides translation, only two things go online: Check for updates (「检查更新」) calls the GitHub API (`api.github.com`; automatic checks can be turned off), and dictionary cards for English words call `dictionaryapi.dev` (only for example sentences when the built-in dictionary has the word, for definitions when it does not).
- **Each credential stays with its owner**: own-key credentials are stored per provider and sent only to the provider they belong to. They are encrypted by Windows in the settings file, and left out of backups by default.
- **Backups** include history, retained originals and text recognized in images. That text can remain in history and backups after the original image is removed. You can encrypt manual and scheduled backups with a passphrase and choose to merge or overwrite on import.
- If the archived settings are damaged, overwrite stops before replacing your history. Merge (「合并导入」) can still recover entries and images without changing your settings. If history was restored but the local settings file was locked, release the lock and choose 「仅重试设置」 to retry only the settings write.
- Export replaces an existing backup only after the new file has been fully written. If entries were imported but some originals could not be saved, keep the archive, check disk space and folder permissions, then merge the same archive again to restore missing images.
- **Updates are signed**: each package is checked against a built-in public key before it installs; if it doesn't match, it isn't installed.

## Ways of thinking

Laozi wrote: "Being and non-being give rise to each other; the difficult and the easy complete each other." Shiyu holds several pairs of seemingly opposite ideas. Each pair takes care of one thing; together they make the tool.

| A pair | How it shows in Shiyu | What it takes care of |
| --- | --- | --- |
| **Greedy ↔ Restrained** | Record every copy; interrupt as little as possible: the badge is off by default, the panel never takes focus, the bar closes once you paste | You never have to decide whether something is worth keeping, and it never breaks your flow |
| **Passive ↔ Active** | What you can't read (foreign → Chinese) goes through selection and the badge; what you want to write (Chinese → foreign) goes through the reverse input box | Reading and writing each get their shortest path |
| **Quick ↔ Complete** | The bar: a column of cards, a few keystrokes away; the History window: filters, tags, bulk actions | The quick one stays light; the complete one is never rushed |
| **Deterministic ↔ Generative** | Whether a copy deserves the badge is judged by rules, not a model; the free engine needs no setup; a model appears only when you connect one and click | Simple things get certain methods; only complex things call in a model |
| **Present ↔ Absent** | The bar needs the keyboard, so it takes focus and hands it back the moment you paste; the panel is only for reading, so it never takes focus | It shows up with exactly what's needed and leaves no trace |
| **Remembering ↔ Forgetting** | Thumbnails forever, full-size images until they expire; the translation log clears on a schedule; some things are never recorded at all | Remember what's worth remembering; forget what should be forgotten |

## Combos

A single feature is a move; chain a few together and you have a routine.

### Read

- **Word lookup in three moves**: select an unfamiliar word → `Win+Alt+Z` → read the dictionary card and hear the word → switch the template at the top to Casual (「口语」) to see how it's said in everyday speech (own key).
- **Working through a long text**: select a passage → `Win+Alt+Z` → switch to the sentence-by-sentence view → keep the useful parts with Save to history; later, a search in the bar finds them, and so does the translation log.
- **Chinese straight to English**: select some Chinese → `Win+Alt+Z`. When your target language is Chinese, Shiyu recognizes the echo and translates into English instead.

### Write

- **Replying to a colleague abroad**: in the chat box, `Win+Alt+Q` → type Chinese → switch the template to Casual → `Enter` to paste (own key). Turn on Auto-copy translation, and the translation also lands in your history, ready to reuse from the bar.
- **Explaining a requirement to an AI**: `Win+Alt+Q` → switch the template to Prompt polish → jot the requirement down in Chinese → `Enter` to polish it → review → `Enter` again (or click `↵`) to paste it into your AI coding assistant (own key).

### Organize

- **Collection basket**: copy freely during the day; in the evening, select the related items in the History window → Merge into note (「合并成笔记」) → copy the result and put it to use; then Suggest tags (「建议标签」) and file them with a click (own key).
- **Finding last week's translation**: History window → the 翻译记录 page → search the original or the translation, and click an entry to expand it in place.

### Everyday

- **Scrapbook**: while writing something long, pin the bar with the pin in its top-right corner, and pin your most-used items to the top of the list; when you need one, press `Win+Alt+V` and then `1`–`9`. The bar stays where it is after pasting.
- **Replacing Win+V**: Settings → Hotkeys (「快捷键」) → turn on Also open with Win+V (「也用 Win+V 呼出」). Your old habit keeps working, and Windows gets `Win+V` back when Shiyu exits.
- **Moving to a new PC**: Settings → General (「常规」) → Backup (「备份」), and export with a passphrase; import on the new machine, choosing merge or overwrite.

## Manual

### Install

Download the installer `shiyu-win-x64-setup.exe` from [Releases](https://github.com/youguoda/shiyu/releases) and run it:

- It installs for the current user only and needs no administrator rights. The default location is `%LOCALAPPDATA%\Programs\Shiyu`, and you can choose another during setup (a new or empty folder).
- You can choose to create a desktop shortcut; the Start menu always gets a 拾语 entry.
- If Shiyu is running, setup and uninstall ask you to exit it from the tray first.
- Uninstall from Windows Settings → Apps. Uninstalling asks whether to also delete your history, translation log and settings. They are kept by default, so a reinstall picks up where you left off.
- The installer is not code-signed, so Windows may say "Windows protected your PC": click "More info" → "Run anyway". To verify the download, `.sha256` and `.sig` signature files sit alongside it.

There is also a portable `shiyu-win-x64.zip`: after verifying it, extract it to a fixed location (for example `%LOCALAPPDATA%\Programs\Shiyu`) and run `Shiyu.App.exe` inside. If you've been using the zip, run the installer and install into the same folder; your history and settings are untouched.

- Both include the .NET runtime; there's nothing else to install.
- Shiyu starts with Windows by default, and the autostart entry points at wherever you actually run it: if you move it, run it once from the new location and autostart follows.
- The tray icon: a left click opens Settings; a right click opens the menu (History (「历史…」), Pause recording (「暂停记录」), check for updates, exit and more). Starting Shiyu again while it's already running also opens Settings.
- Settings → About (「关于」) → Check for updates (「检查更新」) looks for a new version; both the installed and the portable versions update in place.

### Setting up translation

There are two translation methods (right-click the tray icon → Settings → **Translate** (「翻译」) → Translation method (「翻译方式」)):

- **Free engine** (「免费引擎」): no account or key needed. The text is sent to Microsoft Bing Translator's web endpoint, falling back automatically to Tencent TranSmart when Bing is unavailable. These are web endpoints rather than official APIs, so they may change or be rate-limited at any time; each translation is limited to 5,000 characters. Select 「配置翻译 → 保存免费引擎」 on first launch or 「用免费引擎」 on the unconfigured translation panel. Skipping setup does not enable it.
- **Own key** (「自备密钥」): use your own **OpenAI-compatible** model service. Fill in the **base URL** (or pick a provider from the presets, some of them free; presets come with a link to get a key and a Test connection button), the **model** name and the **API key**. Prompt templates, AI actions (summarize, merge into note, rewrite, suggest tags), bulk translation and dictionary cards for Chinese words all need your own key.

To check latency with your own model, choose **Streaming speed test** (「流式测速」). Check the provider and model, then select **Send once** (「发送一次」). Each confirmed run translates only `The meeting starts at nine.` and may incur charges. It uses no clipboard data, saves no history and never retries automatically.

The four times are measured from the start of the request: first response body bytes (possibly a keep-alive), first readable translation, first WPF frame drawing that text, and the stream's end marker. They are not additive. Repeat runs reuse the test connection pool; this does not establish whether the server has warmed up. Output token counts appear only if reported by the provider.

Without any translation service, every clipboard-history feature still works.

### Hotkeys

Global defaults for a new installation. Change them or check their registration in Settings → Hotkeys (「快捷键」). `Win+V` is a separate opt-in switch.

| Hotkey | What it does |
| --- | --- |
| `Win+Alt+V` | Quick paste: open the bar beside your text cursor; it closes after pasting, or stays when pinned |
| `Win+Alt+Z` | Translate selection: translate the text currently selected |
| `Win+Alt+X` | Translate clipboard: the escape hatch when the filter judges wrong |
| `Win+Alt+Q` | Reverse input box: type Chinese beside the current text box and get English |
| (none by default) | Open History |
| `Win+V` (optional) | Also open the bar with Win+V; off by default, and Windows gets it back when you turn it off or Shiyu exits |

Only registered shortcuts take effect and can override shortcuts in other apps. The tray menu shows registered keys only. If a new combination fails, Shiyu keeps the old one. Translate selection needs the original app's selection; if its key is unavailable, copy the text and choose Translate clipboard from the tray. Installs from 0.16.1 or earlier keep `Ctrl+Shift+Z`, `Ctrl+Shift+V`, `Ctrl+Shift+X` and `Alt+Q`. To switch to the new set, use Settings → Hotkeys → Restore all defaults.

In the bar, hold `Ctrl` to see key hints. Use the action letters directly when picking a card or with `Ctrl` in the search box. If search text is selected, `Ctrl+C` copies that selection.

| Key | What it does |
| --- | --- |
| `↑` / `↓` | Choose an item |
| `Enter` | Paste the chosen item into the window you came from |
| `Ctrl+Enter` | Paste the selected text item without formatting. Images and files are not pasted |
| Hold `Ctrl` | Show key hints for available actions |
| `1`–`9`, `0` | Paste items 1–10 just after opening the bar or while picking a card. During search, use `Ctrl` + number |
| Hold `Space` | Preview the chosen item; release to close. In a query, this inserts a space |
| `Ctrl+T` | Pin the preview or open the selected card as a pinned preview |
| `C` / `O` / `P` / `S` | Copy / open / pin / favorite |
| `N` / `G` / `D` / `Z` | Note / group / delete / undo delete (within 5 seconds) |
| `←` / `→` | Switch content type when picking a card or when search is empty. Inside a query, move the caret |
| `Alt+S` | Toggle favorites only. `S` marks the current item as a favorite |
| `Tab` | Switch the tag filter while searching or choosing a card |
| `F6` | Move to the controls, use `Tab` / `Shift+Tab` to choose a button, then press `F6` to return to search |
| `Ctrl+F` | Focus the search box (or just start typing after opening the bar) |
| `Esc` | Back out one layer: close menus and previews first, then clear the search and each filter in turn, and only then hide the bar |

Press `F1` in Settings or choose 「键位速查」 from the tray to see shortcuts by window. In History, `Ctrl+Tab` switches between clipboard history and the translation log, and `F1` shows shortcuts for the current tab. Use `T` to edit tags in the history list. In the translation log list, `C` or `Enter` copies the translation and `O` copies the original. `Ctrl+W` closes History.

In a pinned text preview, `F6` switches between editing and controls. Closing an unsaved draft focuses Keep editing (「继续编辑」). Press `Esc` to return to the draft.

In the reverse input box:

| Key | What it does |
| --- | --- |
| `Enter` / click `↵` | Take the next step: produce the result, or paste it back |
| `Shift+Enter` | New line |
| `Tab` | In the input field, flip the direction (for rewrite templates: switch the output language) |
| `F6` | Move to the controls. Use `Tab` / `Shift+Tab` to select a button, `Enter` to activate it, and `F6` or `Esc` to return to typing |
| `Ctrl+F` | Toggle local lookup. In lookup, `Enter` copies the translation and `Esc` returns to the draft |
| `Ctrl+E` | Switch the prompt template (only when using your own API key) |
| `Esc` | Close without pasting. If pinned, unpin first and cancel any pending paste |

In the translation panel: `Esc` closes it; the top lets you flip the direction and switch templates; the bottom lets you copy the translation, save it to history, read it aloud, or switch to the sentence-by-sentence view.

Preview both reading sizes in Settings → General → Content size (「内容字号」). Reverse input keeps the result buttons outside the scrolling text and temporarily grows if a saved height would hide the controls.

### System requirements

- Windows 11. Shiyu has not been verified on Windows 10: the installer says so up front and lets you carry on, but there may be display glitches (square window corners, an opaque background).
- The installer and the zip both include the .NET runtime; building from source needs the .NET 10 LTS SDK (WPF projects build only on Windows).

### Development

```
src/Shiyu.Core             # pure logic (including SQLite storage); the target of most unit tests
src/Shiyu.Windows          # platform layer: Win32 / WPF interop (clipboard, hotkeys, tray, hooks, speech)
src/Shiyu.App              # WPF UI (bar, history window, settings, onboarding, updates, backups)
tests/Shiyu.Core.Tests     # xUnit unit tests
tests/Shiyu.Windows.Tests  # platform-layer tests (hidden windows, no real hotkeys; safe beside a running Shiyu)
tests/Shiyu.App.Tests      # settings and startup decisions, offscreen Markdown, bar cards and control layouts
tools/                     # on-device UI probes, static checks, installer and dictionary build scripts
server/                    # public translation relay: Cloudflare Worker (TypeScript + vitest; no longer offered in the UI, code frozen)
docs/                      # ADRs, reviews, test plan, manual acceptance checklists
.scratch/                  # tickets (issue tracker): one directory per milestone or review round
spikes/                    # technical spikes
```

Build and test (the same commands as [CI](.github/workflows/ci.yml)):

```powershell
dotnet restore Shiyu.sln
dotnet build Shiyu.sln -c Release --no-restore
dotnet test tests/Shiyu.Core.Tests/Shiyu.Core.Tests.csproj -c Release --no-build
dotnet test tests/Shiyu.Windows.Tests/Shiyu.Windows.Tests.csproj -c Release --no-build
dotnet test tests/Shiyu.App.Tests -c Release --no-build
dotnet test tests/Shiyu.App.Tests -c Debug --no-restore

cd server
npm ci
npm run typecheck
npm test
```

The build output lands in `src/Shiyu.App/bin/Release/net10.0-windows10.0.17763.0/`. **Debug builds** don't register autostart, which suits development.
`global.json` selects a stable 10.0 SDK and allows newer feature bands within 10.0. If you have multiple SDK installations, check `dotnet --version` in the repository root.

Where to read more (these documents are in Chinese):

- [`CONTEXT.md`](CONTEXT.md) — the domain language and settled principles (the authority on terms).
- [`docs/adr/`](docs/adr/) — architecture decision records, including the alternatives that were rejected.
- [`docs/review/`](docs/review/) — the CTO review, the optimization plan, the UI design review and the feature review.
- [`docs/testing/`](docs/testing/) — the test plan and traceability matrix (which layer guards each area, and what is missing).
- [`tools/probes/README.md`](tools/probes/README.md) — on-device UI probes: the regression net for UI changes, run against a Debug build.
- [`.scratch/`](.scratch/) — every ticket and acceptance criterion, per milestone and per review round.
- [`server/README.md`](server/README.md) — the relay Worker's contract, quotas and deployment.

For the intended direction of the UI, see the target mockups in [`docs/review/mockups/`](docs/review/mockups/) (bar / translation panel / settings / history window). **They are design targets filled with placeholder data, not the current interface.**

### License

[MIT](LICENSE) © 2026 youguoda

## Coda

**Picking up and letting go**

In Plato's *Phaedrus*, Socrates tells a story. Theuth, the inventor of writing, presents his invention to Thamus, king of Egypt, promising that it will make people wiser and improve their memory. The king answers that it will do the opposite: trusting in marks outside themselves, people will stop exercising the memory within. What Theuth has found is a remedy not for memory, but for reminding.

Shiyu is exactly such a remedy for reminding. It remembers everything you copied, so you can safely forget; it translates for you, so you can read a foreign paragraph without opening a dictionary. Is that freedom, or dependence?

Borges wrote of Funes, a man who could forget nothing. He remembered every leaf and the shape of every cloud, and yet he could no longer think, because "to think is to forget differences; it is to generalize, to abstract." A perfect memory is not wisdom but a burden. So Shiyu is learning to forget as well: full-size images expire, the translation log clears on a schedule, and passwords are never recorded in the first place. Picking up and letting go are not opposites: let go of what should go, and what you picked up becomes easier to find and to use.

Heidegger observed that a good hammer, while in use, withdraws from view: you see the nail, not the hammer. Only when the hammer breaks does it stand in front of you again. Shiyu wants to be that kind of hammer: the bar closes once you've pasted, the panel never takes your cursor, the badge stays quiet by default. At its best, you almost forget it's there.

But could a tool that makes you forget it also make you forget other things: the word you should have remembered yourself, the English sentence you should have weighed yourself? That is why the panel keeps the dictionary card, the pronunciation and the sentence-by-sentence view. It does not only translate for you; it is also willing to learn alongside you. How far you go is up to you.

Right after "once you have the meaning, you can forget the words", Zhuangzi sighs:

> Where can I find someone who has forgotten words, so that I can have a word with them?

The line contradicts itself: to talk with someone who has forgotten words, you still need words. Perhaps tools and people are like that. We use a tool to remember so that we need not remember, and to translate so that one day we need not translate. Shiyu picks up the words; what it leaves you is the meaning beyond them.
