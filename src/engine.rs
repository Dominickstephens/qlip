//! Ties the queue to the real Wayland clipboard. The rule it maintains, same as
//! the Windows version: while the queue is non-empty, the clipboard holds the
//! item the next paste should produce. A paste is a key bound in Hyprland that
//! runs `qlipboard paste`, which injects Ctrl+V and, after a short settle delay,
//! consumes the item and loads the following one.
//!
//! Everything runs on one thread (the daemon loop); the clipboard watcher, the
//! IPC server, the tray and the picker talk to the engine through events.

use crate::clipboard::{self, Capture};
use crate::config::{config_path, Config};
use crate::ipc::{Event, Request};
use crate::item::{ClipItem, ClipKind};
use crate::queue::{ClipQueue, QueueMode};
use crate::tray::{Tray, UiState};
use serde_json::{json, Value};
use std::sync::mpsc::Sender;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const COALESCE_MS: u64 = 250;
const MAX_HISTORY: usize = 20;

struct Pending {
    consume: Vec<u64>,
    ghost: bool,
    at: Instant,
}

pub struct Engine {
    cfg: Config,
    cfg_path: std::path::PathBuf,
    cfg_mtime: Option<std::time::SystemTime>,
    queue: ClipQueue,
    history: Vec<ClipItem>,
    clipboard_id: Option<u64>,
    clipboard_hash: u64,
    ghost: bool,
    hold: bool,
    pending: Option<Pending>,
    pending_repeat: u32,
    last_captured: Option<(u64, Instant)>,
    last_paste_at: Option<Instant>,
    next_id: u64,
    tx: Sender<Event>,
    ui: Arc<Mutex<UiState>>,
    tray: Option<ksni::blocking::Handle<Tray>>,
    last_tick: Instant,
}

impl Engine {
    pub fn new(cfg: Config, tx: Sender<Event>, ui: Arc<Mutex<UiState>>, tray: Option<ksni::blocking::Handle<Tray>>) -> Self {
        let cfg_path = config_path();
        let cfg_mtime = Config::mtime(&cfg_path);
        let mut e = Engine {
            queue: ClipQueue::new(cfg.queue_mode()),
            cfg,
            cfg_path,
            cfg_mtime,
            history: Vec::new(),
            clipboard_id: None,
            clipboard_hash: 0,
            ghost: false,
            hold: false,
            pending: None,
            pending_repeat: 0,
            last_captured: None,
            last_paste_at: None,
            next_id: 1,
            tx,
            ui,
            tray,
            last_tick: Instant::now(),
        };
        e.update_ui();
        e
    }

    pub fn handle(&mut self, event: Event) -> bool {
        // Returns false when the daemon should shut down.
        match event {
            Event::Capture(cap) => self.on_capture(cap),
            Event::Command(env, reply) => {
                let flash = env.flash
                    && matches!(
                        env.req,
                        Request::Next
                            | Request::Skip
                            | Request::Undo
                            | Request::Hold
                            | Request::Mode { .. }
                            | Request::Toggle
                            | Request::Clear
                            | Request::Front { .. }
                            | Request::Remove { .. }
                            | Request::Move { .. }
                            | Request::PasteAll
                    );
                let (ok, msg, data) = self.command(env.req);
                if flash && ok {
                    // Commands that change what is next get a notification;
                    // pastes and copies stay silent, like the Windows overlay.
                    self.flash(&msg);
                }
                let _ = reply.send(json!({"ok": ok, "message": msg, "data": data}));
            }
            Event::PickResult(index) => {
                let (ok, msg, _) = self.command(Request::Paste { index: Some(index) });
                if ok {
                    self.flash(&msg);
                }
            }
            Event::Shutdown => return false,
        }
        true
    }

    pub fn tick(&mut self) {
        let settle = Duration::from_millis(self.cfg.settle_delay_ms);
        if let Some(p) = &self.pending {
            if p.at.elapsed() >= settle {
                let pending = self.pending.take().unwrap();
                if pending.ghost {
                    self.ghost = false;
                }
                for id in pending.consume {
                    if let Some(item) = self.queue.get(id).cloned() {
                        if self.queue.remove(id) {
                            self.remember(item);
                        }
                    }
                }
                self.sync_to_head();
                self.update_ui();

                if self.pending_repeat > 0 {
                    self.pending_repeat -= 1;
                    self.start_paste();
                }
            }
        }

        if self.last_tick.elapsed() >= Duration::from_secs(1) {
            self.last_tick = Instant::now();
            self.expire();
            self.reload_config();
        }
    }

    // ---- events --------------------------------------------------------

    fn on_capture(&mut self, cap: Capture) {
        if !self.cfg.enabled {
            self.clipboard_id = None;
            self.clipboard_hash = 0;
            self.ghost = false;
            return;
        }
        match cap {
            Capture::Item(formats) => {
                let item = ClipItem::new(self.next_id, formats);
                self.next_id += 1;
                let now = Instant::now();

                // An echo of our own serve, or the same thing copied twice in
                // a row: the item is already known to be on the clipboard.
                let same_as_clipboard = item.hash == self.clipboard_hash;
                let on_behalf_of_queue = self
                    .clipboard_id
                    .map(|id| self.queue.contains(id))
                    .unwrap_or(false);
                let recent_paste = self
                    .last_paste_at
                    .map(|t| t.elapsed() < Duration::from_secs(1))
                    .unwrap_or(false);
                if same_as_clipboard && (on_behalf_of_queue || recent_paste) {
                    return;
                }

                // Captures closer together than the coalesce window are one
                // copy, not two (apps that write the clipboard in steps).
                let coalesce = self
                    .last_captured
                    .map(|(id, at)| at.elapsed() < Duration::from_millis(COALESCE_MS) && self.queue.contains(id));
                if let Some((id, _)) = self.last_captured {
                    if coalesce == Some(true) {
                        self.queue.replace(id, item.clone());
                    } else {
                        self.queue.add(
                            item.clone(),
                            self.cfg.max_items,
                            self.cfg.max_total_mb * 1024 * 1024,
                        );
                    }
                } else {
                    self.queue.add(item.clone(), self.cfg.max_items, self.cfg.max_total_mb * 1024 * 1024);
                }

                self.last_captured = Some((item.id, now));
                self.clipboard_id = Some(item.id);
                self.clipboard_hash = item.hash;
                self.ghost = false;
            }
            Capture::Secret => {
                // A password manager marked the copy private: leave it on the
                // clipboard for one paste; the queue stays untouched.
                self.clipboard_id = None;
                self.ghost = self.queue.count() > 0;
            }
            Capture::Oversize => {
                self.clipboard_id = None;
                self.ghost = self.queue.count() > 0;
            }
            Capture::Empty => {
                // The clipboard owner went away (e.g. the copying app closed).
                // Unlike Windows, this happens on Wayland, so the queue takes
                // the clipboard back and serves the head again.
                self.clipboard_id = None;
                self.ghost = false;
            }
        }
        self.sync_to_head();
        self.update_ui();
    }

    /// Make the clipboard hold the item that should be pasted next.
    fn sync_to_head(&mut self) {
        let Some(head) = self.queue.head().cloned() else { return };
        if self.ghost || self.clipboard_id == Some(head.id) {
            return;
        }
        match clipboard::serve_item(&head) {
            Ok(()) => {
                self.clipboard_id = Some(head.id);
                self.clipboard_hash = head.hash;
            }
            Err(e) => {
                eprintln!("qlipboard: {e}");
                self.clipboard_id = None;
                self.ghost = true;
            }
        }
    }

    fn expire(&mut self) {
        if !self.cfg.enabled
            || self.cfg.expire_minutes <= 0.0
            || self.hold
            || self.pending.is_some()
            || self.queue.count() == 0
        {
            return;
        }
        let removed = self
            .queue
            .remove_older_than(Instant::now() - Duration::from_secs_f64(self.cfg.expire_minutes * 60.0));
        if removed > 0 {
            if self.queue.count() == 0 {
                self.ghost = false;
            }
            self.sync_to_head();
            self.update_ui();
        }
    }

    fn reload_config(&mut self) {
        let mtime = Config::mtime(&self.cfg_path);
        if mtime == self.cfg_mtime {
            return;
        }
        self.cfg_mtime = mtime;
        if let Some(cfg) = Config::load(&self.cfg_path) {
            self.apply_config(cfg);
        } else {
            self.flash("config file could not be parsed; keeping current settings");
        }
    }

    fn apply_config(&mut self, cfg: Config) {
        let was_enabled = self.cfg.enabled;
        self.cfg = cfg;
        self.queue.mode = self.cfg.queue_mode();
        if !self.cfg.enabled || !was_enabled {
            // Off means a plain clipboard; coming back on starts empty.
            self.queue.clear();
            self.history.clear();
            self.clipboard_id = None;
            self.clipboard_hash = 0;
            self.ghost = false;
            self.hold = false;
            self.pending = None;
            self.last_captured = None;
        } else {
            self.sync_to_head();
        }
        self.update_ui();
    }

    fn persist(&mut self) {
        if let Err(e) = self.cfg.save(&self.cfg_path) {
            eprintln!("qlipboard: could not save config: {e}");
        }
        self.cfg_mtime = Config::mtime(&self.cfg_path);
    }

    // ---- commands ------------------------------------------------------

    fn command(&mut self, req: Request) -> (bool, String, Value) {
        match req {
            Request::Status => self.cmd_status(),
            Request::List => self.cmd_list(),
            Request::Paste { index } => ok3(self.cmd_paste(index)),
            Request::Next => ok3(self.cmd_next()),
            Request::Skip => match self.cmd_skip() {
                Some(msg) => ok3(msg),
                None => (false, "nothing to skip".into(), Value::Null),
            },
            Request::Undo => match self.cmd_undo() {
                Some(msg) => ok3(msg),
                None => (false, "nothing to undo".into(), Value::Null),
            },
            Request::Hold => {
                self.hold = !self.hold && self.cfg.enabled;
                self.update_ui();
                ok3(if self.hold { "hold on: pastes repeat the current item".into() } else { "hold off".into() })
            }
            Request::Clear => {
                self.queue.clear();
                self.history.clear();
                self.ghost = false;
                self.update_ui();
                ok3("queue cleared".into())
            }
            Request::Mode { set } => {
                let mode = match set.as_deref().map(str::trim).map(str::to_ascii_uppercase).as_deref() {
                    Some("LIFO") => Some(QueueMode::Lifo),
                    Some("FIFO") => Some(QueueMode::Fifo),
                    Some(_) => return (false, "mode must be LIFO or FIFO".into(), Value::Null),
                    None => Some(match self.queue.mode {
                        QueueMode::Lifo => QueueMode::Fifo,
                        QueueMode::Fifo => QueueMode::Lifo,
                    }),
                };
                let mode = mode.unwrap();
                self.queue.mode = mode;
                self.cfg.mode = mode.label().into();
                self.persist();
                self.sync_to_head();
                self.update_ui();
                ok3(format!("mode: {}", mode.label()))
            }
            Request::Toggle => {
                self.cfg.enabled = !self.cfg.enabled;
                if !self.cfg.enabled {
                    self.queue.clear();
                    self.history.clear();
                    self.clipboard_id = None;
                    self.clipboard_hash = 0;
                    self.ghost = false;
                    self.hold = false;
                    self.pending = None;
                }
                self.persist();
                self.update_ui();
                ok3(if self.cfg.enabled { "queue on".into() } else { "queue off: plain clipboard".into() })
            }
            Request::PasteAll => match self.cmd_paste_all() {
                Ok(msg) => ok3(msg),
                Err(msg) => (false, msg, Value::Null),
            },
            Request::Pick => {
                if self.queue.count() == 0 {
                    return (false, "queue is empty".into(), Value::Null);
                }
                if let Err(msg) = self.spawn_picker() {
                    return (false, msg, Value::Null);
                }
                ok3("".into())
            }
            Request::Remove { index } => {
                let Some(item) = self.queue.at_paste_position(index).cloned() else {
                    return (false, format!("no item at position {index}"), Value::Null);
                };
                self.queue.remove(item.id);
                let was_on_clipboard = self.clipboard_id == Some(item.id);
                if self.queue.count() == 0 {
                    self.ghost = false;
                    if was_on_clipboard {
                        let _ = clipboard::clear_clipboard();
                        self.clipboard_id = None;
                    }
                }
                self.sync_to_head();
                self.update_ui();
                ok3(format!("removed: {}", item.preview))
            }
            Request::Front { index } => {
                let Some(item) = self.queue.at_paste_position(index) else {
                    return (false, format!("no item at position {index}"), Value::Null);
                };
                let id = item.id;
                let preview = item.preview.clone();
                self.queue.move_to_head(id);
                self.sync_to_head();
                self.update_ui();
                ok3(format!("next: {preview}"))
            }
            Request::Move { index, to } => {
                let Some(item) = self.queue.at_paste_position(index) else {
                    return (false, format!("no item at position {index}"), Value::Null);
                };
                let id = item.id;
                if !self.queue.move_to_paste_position(id, to) {
                    return (false, "could not move item".into(), Value::Null);
                }
                self.sync_to_head();
                self.update_ui();
                ok3("queue reordered".into())
            }
        }
    }

    fn cmd_status(&mut self) -> (bool, String, Value) {
        let next = self.queue.head().map(|h| h.preview.clone()).unwrap_or_default();
        (
            true,
            String::new(),
            json!({
                "enabled": self.cfg.enabled,
                "mode": self.queue.mode.label(),
                "hold": self.hold,
                "count": self.queue.count(),
                "next": next,
                "canUndo": !self.history.is_empty(),
            }),
        )
    }

    fn cmd_list(&mut self) -> (bool, String, Value) {
        let items: Vec<Value> = self
            .queue
            .in_paste_order()
            .iter()
            .enumerate()
            .map(|(i, item)| {
                json!({
                    "index": i,
                    "preview": item.preview,
                    "kind": item.kind.label(),
                    "size": item.size_label(),
                    "ageSeconds": item.queued_at.elapsed().as_secs(),
                })
            })
            .collect();
        (true, String::new(), Value::Array(items))
    }

    /// Consume one item: inject Ctrl+V and advance the queue after the settle
    /// delay. With an index, pastes that item out of turn.
    fn cmd_paste(&mut self, index: Option<usize>) -> String {
        self.last_paste_at = Some(Instant::now());
        if !self.cfg.enabled {
            self.inject();
            return "queue is off; plain paste".into();
        }
        if self.pending.is_some() {
            // A paste is still settling; queue this press and let the tick
            // replay it (one settle period apart), like the Windows version.
            self.pending_repeat = self.pending_repeat.saturating_add(1);
            return "paste queued".into();
        }

        let target: Option<(u64, String)> = match index {
            Some(i) => self.queue.at_paste_position(i).map(|it| (it.id, it.preview.clone())),
            None => self.queue.head().map(|it| (it.id, it.preview.clone())),
        };

        match target {
            Some((id, preview)) if index.is_some() => {
                // Picked out of turn: it becomes next and is served now.
                self.ghost = false;
                self.queue.move_to_head(id);
                self.sync_to_head();
                if self.clipboard_id != Some(id) {
                    return "could not load the item onto the clipboard".into();
                }
                let consume = if self.hold { vec![]} else { vec![id] };
                self.pending = Some(Pending { consume, ghost: false, at: Instant::now() });
                self.inject();
                self.update_ui();
                format!("pasted: {preview}")
            }
            Some((id, preview)) => {
                if self.ghost {
                    // The clipboard holds something we did not queue: this paste
                    // passes it through, then the queue takes over again.
                    self.pending = Some(Pending { consume: vec![], ghost: true, at: Instant::now() });
                    self.inject();
                    self.update_ui();
                    return "passed through unqueued content".into();
                }
                self.sync_to_head();
                if self.clipboard_id != Some(id) {
                    self.inject();
                    return "could not load the item onto the clipboard".into();
                }
                let consume = if self.hold { vec![] } else { vec![id] };
                self.pending = Some(Pending { consume, ghost: false, at: Instant::now() });
                self.inject();
                self.update_ui();
                if self.hold {
                    format!("hold: repeating \"{preview}\"")
                } else {
                    format!("pasted: {preview}")
                }
            }
            None => {
                if self.ghost {
                    self.pending = Some(Pending { consume: vec![], ghost: true, at: Instant::now() });
                    self.inject();
                    return "passed through unqueued content".into();
                }
                self.inject();
                "queue is empty; plain paste".into()
            }
        }
    }

    /// Advance to the next item without injecting a paste: the user presses
    /// Ctrl+V themselves.
    fn cmd_next(&mut self) -> String {
        if !self.cfg.enabled {
            return "queue is off".into();
        }
        if self.hold {
            return "hold is on; pastes repeat the current item".into();
        }
        let Some(head) = self.queue.head().cloned() else {
            return "queue is empty".into();
        };
        if self.ghost {
            self.ghost = false;
            self.sync_to_head();
            self.update_ui();
            return format!("next: {}", self.queue.head().map(|h| h.preview.clone()).unwrap_or_default());
        }
        self.queue.remove(head.id);
        self.remember(head);
        self.sync_to_head();
        self.update_ui();
        let msg = match self.queue.head() {
            Some(h) => format!("next: {}", h.preview),
            None => "queue is empty; the last item stays on the clipboard".into(),
        };
        msg
    }

    fn cmd_skip(&mut self) -> Option<String> {
        if !self.cfg.enabled || self.pending.is_some() {
            return None;
        }
        let head = self.queue.head().cloned()?;
        self.queue.remove(head.id);
        self.remember(head);
        if self.queue.count() == 0 {
            self.ghost = false;
        }
        self.sync_to_head();
        self.update_ui();
        Some(match self.queue.head() {
            Some(h) => format!("skipped; next: {}", h.preview),
            None => "skipped; queue is empty".into(),
        })
    }

    fn cmd_undo(&mut self) -> Option<String> {
        if !self.cfg.enabled || self.pending.is_some() {
            return None;
        }
        let mut item = self.history.pop()?;
        item.queued_at = Instant::now();
        let preview = item.preview.clone();
        self.queue.push_head(item);
        self.sync_to_head();
        self.update_ui();
        Some(format!("undone; next: {preview}"))
    }

    fn cmd_paste_all(&mut self) -> Result<String, String> {
        if !self.cfg.enabled || self.queue.count() == 0 {
            return Err("queue is empty".into());
        }
        if self.pending.is_some() {
            return Err("a paste is already settling".into());
        }
        let mut texts: Vec<String> = Vec::new();
        let mut consume: Vec<u64> = Vec::new();
        let mut others = 0usize;
        for item in self.queue.in_paste_order() {
            if item.kind == ClipKind::Text || item.kind == ClipKind::Other {
                if let Some(t) = item.text() {
                    texts.push(t);
                    consume.push(item.id);
                    continue;
                }
            }
            others += 1;
        }
        if texts.is_empty() {
            return Err("no text items in the queue".into());
        }
        let separator = self.cfg.paste_all_separator.replace("\r\n", "\n").replace('\n', "\r\n");
        let joined = texts.join(&separator);
        clipboard::serve_text(joined.clone())?;
        // The joined text is not a queued item, but its hash must be known so
        // that the echo of our own serve is not queued as a fresh copy.
        let joined_item = ClipItem::new(
            self.next_id,
            vec![crate::item::ClipFormat {
                mime: "text/plain;charset=utf-8".into(),
                data: Arc::new(joined.into_bytes()),
            }],
        );
        self.clipboard_hash = joined_item.hash;
        self.clipboard_id = None;
        self.ghost = false;
        let consume = if self.hold { vec![] } else { consume };
        self.pending = Some(Pending { consume, ghost: false, at: Instant::now() });
        self.inject();
        self.last_paste_at = Some(Instant::now());
        self.update_ui();
        Ok(format!(
            "pasted {} text items{}",
            texts.len(),
            if others > 0 { format!(", {others} non-text items left in the queue") } else { String::new() }
        ))
    }

    fn spawn_picker(&self) -> Result<(), String> {
        let lines: Vec<String> = self
            .queue
            .in_paste_order()
            .iter()
            .enumerate()
            .map(|(i, item)| format!("{}) {} — {}, {}", i + 1, item.preview, item.kind.label(), item.size_label()))
            .collect();
        let tx = self.tx.clone();
        let cmd = self.cfg.picker_command.clone();
        std::thread::Builder::new()
            .name("qlipboard-picker".into())
            .spawn(move || {
                use std::io::Write;
                use std::process::{Command, Stdio};
                let Ok(mut child) = Command::new("sh")
                    .arg("-c")
                    .arg(&cmd)
                    .stdin(Stdio::piped())
                    .stdout(Stdio::piped())
                    .spawn()
                else {
                    return; // nothing chosen
                };
                let mut stdin = child.stdin.take().unwrap();
                let _ = stdin.write_all(lines.join("\n").as_bytes());
                drop(stdin);
                let out = child.wait_with_output().ok();
                // An empty or unparsable answer means the picker was cancelled.
                let chosen = out
                    .and_then(|o| String::from_utf8(o.stdout).ok())
                    .and_then(|s| {
                        let n = s.trim().split(')').next()?.trim().parse::<usize>().ok()?;
                        (n >= 1 && n <= lines.len()).then_some(n - 1)
                    });
                if let Some(index) = chosen {
                    let _ = tx.send(Event::PickResult(index));
                }
            })
            .map_err(|e| format!("could not start the picker: {e}"))?;
        Ok(())
    }

    fn inject(&self) {
        use std::process::{Command, Stdio};
        let cmd = self.inject_command_for_focused();
        std::thread::spawn(move || {
            let _ = Command::new("sh")
                .arg("-c")
                .arg(&cmd)
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .status();
        });
    }

    /// Terminals do not paste on plain Ctrl+V, so they get Ctrl+Shift+V.
    fn inject_command_for_focused(&self) -> String {
        if self.cfg.terminal_classes.is_empty() {
            return self.cfg.inject_command.clone();
        }
        let focused = std::process::Command::new("hyprctl")
            .args(["-j", "activewindow"])
            .output()
            .ok()
            .and_then(|o| serde_json::from_slice::<serde_json::Value>(&o.stdout).ok())
            .and_then(|v| {
                v.get("class")
                    .or_else(|| v.get("initialClass"))
                    .and_then(|c| c.as_str())
                    .map(|s| s.to_lowercase())
            });
        match focused {
            Some(class) if self.cfg.terminal_classes.iter().any(|t| {
                let t = t.to_lowercase();
                !t.is_empty() && (class == t || class.starts_with(&t))
            }) => self.cfg.inject_command_terminal.clone(),
            _ => self.cfg.inject_command.clone(),
        }
    }

    /// Begin a paste of the current head, used to replay presses that were
    /// queued while a previous paste was still settling.
    fn start_paste(&mut self) {
        self.last_paste_at = Some(Instant::now());
        match self.queue.head().map(|it| it.id) {
            Some(id) if !self.ghost => {
                self.sync_to_head();
                if self.clipboard_id != Some(id) {
                    self.inject();
                    self.update_ui();
                    return;
                }
                let consume = if self.hold { vec![] } else { vec![id] };
                self.pending = Some(Pending { consume, ghost: false, at: Instant::now() });
                self.inject();
            }
            Some(_) => {
                // Ghost content: pass it through, then the queue resumes.
                self.pending = Some(Pending { consume: vec![], ghost: true, at: Instant::now() });
                self.inject();
            }
            None => {
                self.inject(); // plain paste; the last item sticks
            }
        }
        self.update_ui();
    }

    fn remember(&mut self, item: ClipItem) {
        self.history.push(item);
        while self.history.len() > MAX_HISTORY {
            self.history.remove(0);
        }
    }

    fn flash(&self, msg: &str) {
        if !self.cfg.show_overlay || msg.is_empty() {
            return;
        }
        use std::process::{Command, Stdio};
        let msg = msg.to_string();
        std::thread::spawn(move || {
            let _ = Command::new("notify-send")
                .arg("-h")
                .arg("string:x-dunst-stack-tag=qlipboard")
                .arg("-a")
                .arg("qlipboard")
                .arg("qlipboard")
                .arg(msg)
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .status();
        });
    }

    fn update_ui(&mut self) {
        if let Ok(mut ui) = self.ui.lock() {
            ui.enabled = self.cfg.enabled;
            ui.mode = self.queue.mode;
            ui.hold = self.hold;
            ui.count = self.queue.count();
            ui.next_preview = self.queue.head().map(|h| h.preview.clone()).unwrap_or_default();
            ui.can_undo = !self.history.is_empty();
        }
        if let Some(tray) = &self.tray {
            tray.update(|_| ());
        }
    }
}

fn ok3(msg: String) -> (bool, String, Value) {
    (true, msg, Value::Null)
}
