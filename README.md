# qlipboard

A queue-based clipboard. Every copy is added to a queue and every paste takes
one item off it.

Two implementations live in this repo:

- **Linux / Wayland (Hyprland), Rust** — this directory, installable from the
  AUR as `qlipboard`.
- **Windows, C#** — [`windows/`](windows/README.md), built with `build.ps1`.

This README covers the Linux/Wayland version.

- **LIFO** (default): copy A, then B. Paste gives B, then A.
- **FIFO**: copy A, then B. Paste gives A, then B.

On Wayland no application can intercept Ctrl+V inside another app, so qlipboard
works differently from the Windows version: the daemon keeps the clipboard
always holding the item that should paste next.

Two ways to use it:

- **Injection mode (default):** bind `qlipboard paste` — one keypress pastes
  the next item into the focused app and advances the queue. It injects
  Ctrl+V (or Ctrl+Shift+V in terminals) via `ydotool`.
- **Advance mode:** bind `qlipboard next` instead — it consumes the current
  item and loads the next onto the clipboard, and you paste with your normal
  keys. Use this if your compositor does not deliver synthetic keystrokes to
  windows: verify with `wtype hello` in a focused text field (broken on some
  Hyprland 0.56–0.57 builds, see hyprwm/Hyprland#16517). Flipping between the
  modes is a one-line bind change.

## Install (Arch, AUR)

```
paru -S qlipboard
```

It depends on `ydotool` (which injects the Ctrl+V; enable its daemon with
`systemctl --user enable --now ydotool` — your user needs access to
`/dev/uinput`, on Arch via membership of the `input` group). The picker defaults to
`fuzzel` but any dmenu-capable launcher works (`wofi`, `rofi`, `bemenu`).
Start the daemon at login:

```ini
# hyprland.conf
exec-once = qlipboard daemon
```

### Recommended key bindings

Use `bindr` (on release) so your modifier key is no longer held down when
qlipboard injects Ctrl+V:

```ini
bindr = SUPER, V, exec, qlipboard paste
bindr = CTRL_ALT, Q, exec, qlipboard toggle
bindr = CTRL_ALT, M, exec, qlipboard mode
bindr = CTRL_ALT, H, exec, qlipboard hold
bindr = CTRL_ALT, X, exec, qlipboard skip
bindr = CTRL_ALT, Z, exec, qlipboard undo
bindr = CTRL_ALT, A, exec, qlipboard all
bindr = CTRL_ALT, SPACE, exec, qlipboard pick
bindr = CTRL_ALT, BACKSPACE, exec, qlipboard clear
```

Bound keys run without a terminal, so the daemon shows a small notification
confirming what happened (new mode, which item is next, …). Copies and pastes
never show one.

## Using it

| Command | Action |
|---|---|
| `qlipboard paste [N]` | Paste the next item (or item N) and advance the queue |
| `qlipboard next` | Advance without injecting a paste (you press Ctrl+V yourself) |
| `qlipboard hold` | Pastes repeat the current item until pressed again |
| `qlipboard skip` | Drop the next item without pasting it |
| `qlipboard undo` | Put the last pasted/skipped item back at the front |
| `qlipboard all` | Paste every text item at once, one per line |
| `qlipboard pick` | Choose an item from the queue (fuzzel or any dmenu-style launcher) |
| `qlipboard list` | Show the queue in paste order |
| `qlipboard mode [LIFO\|FIFO]` | Switch or set the paste order |
| `qlipboard toggle` | Turn the queue on or off |
| `qlipboard clear` | Empty the queue |
| `qlipboard remove N` / `qlipboard front N` / `qlipboard move N M` | Manage items (1-based, as shown by `list`) |
| `qlipboard status` | Show mode, size, hold and enable state |

The tray icon (Waybar and other StatusNotifierItem hosts) is a stack of cards
with the number of queued items on the front card. It is blue in LIFO, green in
FIFO, amber while holding and grey when off. Left-click opens the picker;
right-click gives the full menu.

In terminals most apps do not paste on plain Ctrl+V, so qlipboard checks the
focused window's class (via `hyprctl`) and injects Ctrl+Shift+V there instead.
The class list and both injection commands are in the config.

Behaviour worth knowing — all ported from the Windows original:

- **Any format, mixed freely.** Each item keeps every MIME type the source app
  offered: text, HTML, images, files. A queue can hold a file, then an image,
  then text.
- **The last item sticks.** Once the queue is used up, the final item stays on
  the clipboard, so further plain pastes repeat it like a normal clipboard.
- **Switching mode keeps the queue.** Only the paste order changes.
- **Old items expire.** Anything copied but not pasted within 10 minutes
  (configurable) is dropped. Nothing expires while hold is on.
- **Undo restores the queue, not the document.** It puts the item back as next.
  It remembers the last 20 items.
- **Paste all is text only.** Images and files stay in the queue.
- **Off means off.** Turning the queue off empties it and leaves a plain
  clipboard.
- **Copying the same thing twice in a row** counts as one item.
- **Passwords are not queued.** Content marked with the
  `x-kde-passwordManagerHint: secret` hint (KDE Connect, wl-clipboard's
  `--sensitive`, password managers) is left alone for one paste.

## Configuration

Settings live in `~/.config/qlipboard/config.json` (`qlipboard config` opens it) and are
picked up as soon as the file is saved.

| Setting | Default | Meaning |
|---|---|---|
| `mode` | `"LIFO"` | `"LIFO"` or `"FIFO"` |
| `enabled` | `true` | Queue on or off |
| `expireMinutes` | `10` | Unpasted items expire after this; `0` = never |
| `maxItems` | `50` | Oldest items are dropped beyond this |
| `settleDelayMs` | `150` | How long after an injected paste the queue advances |
| `maxItemMB` | `64` | Copies larger than this are passed through, not queued |
| `maxTotalMB` | `256` | Memory limit for the whole queue |
| `showOverlay` | `true` | Notification feedback for bound keys |
| `pasteAllSeparator` | `"\n"` | Joiner used by paste-all |
| `injectCommand` | `ydotool key 29:1 47:1 47:0 29:0` | How Ctrl+V is injected (uinput key codes: 29=ctrl, 47=v) |
| `injectCommandTerminal` | `ydotool key 29:1 42:1 47:1 47:0 42:0 29:0` | What terminals get instead: most do not paste on plain Ctrl+V (42=shift) |
| `terminalClasses` | `["foot", "kitty", …]` | Focused window classes that get the terminal injection (prefix match) |
| `pickerCommand` | `fuzzel --dmenu --prompt=qlipboard` | Picker used by `qlipboard pick` (stdin in, chosen line out) |

## Building from source

```
cargo build --release
cargo test
```

Rust only; no wl-clipboard binaries needed — the Wayland data-control protocol
is spoken directly via `wl-clipboard-rs`.
