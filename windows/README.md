# qlip (Windows)

A queue-based clipboard for Windows. Every copy is added to a queue and every paste
takes one item off it.

The same queue concept is also implemented for Linux/Wayland (Hyprland) in
Rust, in the [repository root](../README.md).

- **LIFO** (default): copy A, then B. Paste gives B, then A.
- **FIFO**: copy A, then B. Paste gives A, then B.

It runs as a tray icon and works in every app, because it sits at the Windows
clipboard level rather than inside one program.

## Build and run

No installs are needed; the build uses the C# compiler that ships with Windows.

```powershell
.\build.ps1            # produces bin\qlip.exe
.\bin\qlip.exe       # start it (tray icon appears)
```

To start it automatically at sign-in, tick **Start with Windows** in the tray menu.

## Using it

Copy and paste as usual (Ctrl+C / Ctrl+V). Ctrl+Shift+V and Shift+Insert also
consume an item.

| Hotkey | Action |
|---|---|
| Ctrl+Alt+Q | Turn the queue on or off |
| Ctrl+Alt+M | Switch between LIFO and FIFO |
| Ctrl+Alt+H | Hold: pastes repeat the current item until you press it again |
| Ctrl+Alt+X | Skip: drop the next item without pasting it |
| Ctrl+Alt+Z | Undo: put the last pasted or skipped item back at the front |
| Ctrl+Alt+A | Paste all: paste every text item at once, one per line |
| Ctrl+Alt+Space | Show the queue at the mouse pointer; pick an item to paste it now |
| Ctrl+Alt+Backspace | Clear the queue |

The tray icon is a stack of cards with the number of queued items on the front
(the stack grows to three cards as the queue fills). It is blue in LIFO, green in FIFO,
amber while holding and grey when off.

Click the icon to open the panel:

- an on/off switch and a LIFO/FIFO selector at the top;
- the queue in the order it will paste, each item with its type, size and age.
  Drag an item up or down to change where it pastes. Click one to make it next,
  or hover over it for the move-to-front and remove buttons. The mouse wheel
  scrolls a long queue;
- Hold, Skip, Undo and Clear buttons, each showing its hotkey;
- Config (opens the config file), Run at startup, and Exit along the bottom.

It closes when you click elsewhere or press Esc. Right-clicking the icon gives
the same actions as a compact menu.

Pressing a hotkey shows a small label next to the text cursor (or the mouse
pointer) confirming what happened, for example the new mode or which item is
now next. Copying and pasting never show it.

Behaviour worth knowing:

- **Any format, mixed freely.** Each item keeps everything the source app copied:
  plain text, rich text, HTML, images, files, spreadsheet cells. A queue can hold a
  file, then an image, then text.
- **Pasting an item several times.** Press Ctrl+Alt+H to hold, paste as many
  times as you like, then press it again to carry on through the queue. Copies
  made while holding are still queued. Hold is not remembered across restarts.
- **The last item sticks.** Once the queue is used up, the final item stays on the
  clipboard, so further pastes repeat it like a normal clipboard.
- **Switching mode keeps the queue.** Only the paste order changes.
- **Right-click > Paste** pastes the next item but does not advance the queue. Only
  the keyboard shortcuts advance it.
- **Old items expire.** Anything copied but not pasted within 10 minutes is
  dropped from the queue, so a forgotten copy does not turn up in a later paste.
  Nothing expires while hold is on.
- **Undo restores the queue, not the document.** It puts the item back as next;
  use the app's own undo to remove the pasted text. It remembers the last 20 items.
- **Paste all is text only.** Items are joined as plain text, so rich formatting
  is dropped. Images and files stay in the queue.
- **Picking from the pop-up** pastes that item straight away, out of turn. The
  digits 1 to 9 choose a row from the keyboard.
- **Off means off.** Turning the queue off empties it and leaves the plain Windows
  clipboard.
- **Copying the same thing twice in a row** counts as one item.
- **Passwords are not queued.** Content that a password manager marks as private is
  left on the clipboard for one paste and then replaced by the next queued item.

## Configuration

Settings live in `%APPDATA%\qlip\config.json` (tray menu > **Open config file**).
Changes are picked up as soon as the file is saved.

| Setting | Default | Meaning |
|---|---|---|
| `mode` | `"LIFO"` | `"LIFO"` or `"FIFO"` |
| `enabled` | `true` | Queue on or off |
| `maxItems` | `50` | Oldest items are dropped beyond this |
| `settleDelayMs` | `150` | How long after a paste before the next item is loaded |
| `maxItemMB` | `64` | Copies larger than this are not queued |
| `maxTotalMB` | `256` | Memory limit for the whole queue |
| `expireMinutes` | `10` | Items not pasted within this time are dropped; `0` keeps them forever |
| `showOverlay` | `true` | Show the on-screen label when a hotkey is pressed |
| `pasteAllSeparator` | `"\n"` | Text placed between items by paste all |
| `startWithWindows` | `false` | Launch at sign-in |
| `hotkeys` | see above | `toggle`, `switchMode`, `hold`, `skip`, `undo`, `pasteAll`, `showQueue`, `clear`; an empty string disables one |
| `excludedApps` | `[]` | Program names (for example `"KeePass"`) where qlip neither queues copies nor consumes on paste |

## Limits

- **Slow apps.** Windows gives no signal that an app has finished reading the
  clipboard, so qlip waits `settleDelayMs` after a paste before loading the next
  item. If an app (a laggy remote desktop session, say) pastes the wrong item,
  raise that value.
- **Programs running as administrator.** Windows hides their keystrokes from
  qlip, so pasting into them does not advance the queue.
- **Apps where Ctrl+V is not paste** still advance the queue. Add them to
  `excludedApps`.

## How it works

While the queue is non-empty, the real clipboard always holds the item that should
be pasted next. A keyboard hook notices the paste keystroke and lets it through
untouched; after the settle delay the item is removed and the following one is
written to the clipboard. Pastes that arrive faster than that are held back and
re-sent in order.

| File | Role |
|---|---|
| `src/ClipQueue.cs` | The queue and LIFO/FIFO ordering |
| `src/ClipboardIO.cs` | Capturing and restoring every clipboard format |
| `src/Engine.cs` | Keeps the clipboard in step with the queue |
| `src/PasteHook.cs` | Paste-keystroke detection |
| `src/Program.cs`, `src/Config.cs` | Startup, hotkeys, settings |
| `src/Tray.cs`, `src/Flyout.cs`, `src/IconArt.cs`, `src/Overlay.cs` | Tray icon, panel and menus, pop-up picker, on-screen label |

## Releases

Pushing a version tag makes GitHub build `qlip.exe` with that version stamped in
and publish it as a release (see `.github/workflows/release.yml`):

```powershell
git tag v1.2.0
git push origin v1.2.0
```

The version appears in the exe's file properties and at the bottom of the tray
menu. A local build without `-Version` is marked `dev`.

## Tests

```powershell
.\build.ps1 -Test
```

This runs the queue-logic tests and an end-to-end test that starts qlip with a
temporary config, makes real copies and sends real Ctrl+V keystrokes into its own
window. The end-to-end test takes the keyboard focus and overwrites the clipboard
for about a minute, and needs qlip not to be running already.

Errors are logged to `qlip.log` next to the config file; run with `--debug` for a
full trace.
