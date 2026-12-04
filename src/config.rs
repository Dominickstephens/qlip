//! Settings, ported from the Windows config with Wayland-specific additions.
//! Lives in ~/.config/qlipboard/config.json and is reloaded as soon as it changes.

use crate::queue::QueueMode;
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
use std::time::SystemTime;

pub fn config_path() -> PathBuf {
    dirs::config_dir()
        .unwrap_or_else(|| PathBuf::from("."))
        .join("qlipboard")
        .join("config.json")
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Config {
    /// "LIFO" or "FIFO".
    pub mode: String,
    pub enabled: bool,
    /// 0 = items never expire.
    pub expire_minutes: f64,
    pub max_items: usize,
    /// How long after an injected paste before the queue advances.
    pub settle_delay_ms: u64,
    #[serde(rename = "maxItemMB")]
    pub max_item_mb: u64,
    #[serde(rename = "maxTotalMB")]
    pub max_total_mb: u64,
    /// Show desktop notifications for command feedback.
    pub show_overlay: bool,
    pub paste_all_separator: String,
    /// Command that injects a Ctrl+V into the focused app.
    pub inject_command: String,
    /// Command injected into terminal windows, which do not paste on Ctrl+V.
    #[serde(default = "default_inject_command_terminal")]
    pub inject_command_terminal: String,
    /// Window classes that get the terminal injection (prefix match, case-insensitive).
    #[serde(default = "default_terminal_classes")]
    pub terminal_classes: Vec<String>,
    /// Command that shows a picker; receives items on stdin, prints the chosen line.
    /// Any dmenu-capable launcher works (fuzzel, wofi, rofi, bemenu).
    pub picker_command: String,
}

fn default_inject_command_terminal() -> String {
    "wtype -M ctrl -M shift -k v -m shift -m ctrl".into()
}

fn default_terminal_classes() -> Vec<String> {
    [
        "foot", "footclient", "kitty", "alacritty", "wezterm", "org.wezfctf.wezterm",
        "konsole", "org.kde.konsole", "xfce4-terminal", "gnome-terminal", "xterm",
        "urxvt", "rxvt", "terminator", "ptyxis", "org.gnome.Ptyxis",
    ]
    .iter()
    .map(|s| s.to_string())
    .collect()
}

impl Default for Config {
    fn default() -> Self {
        Config {
            mode: "LIFO".into(),
            enabled: true,
            expire_minutes: 10.0,
            max_items: 50,
            settle_delay_ms: 150,
            max_item_mb: 64,
            max_total_mb: 256,
            show_overlay: true,
            paste_all_separator: "\n".into(),
            inject_command: "wtype -M ctrl -k v -m ctrl".into(),
            inject_command_terminal: "wtype -M ctrl -M shift -k v -m shift -m ctrl".into(),
            terminal_classes: default_terminal_classes(),
            picker_command: "fuzzel --dmenu --prompt=qlipboard".into(),
        }
    }
}

impl Config {
    pub fn queue_mode(&self) -> QueueMode {
        if self.mode.eq_ignore_ascii_case("FIFO") {
            QueueMode::Fifo
        } else {
            QueueMode::Lifo
        }
    }

    /// Returns None when the file exists but cannot be parsed, so the caller
    /// keeps its current settings (same contract as the Windows version).
    pub fn load(path: &std::path::Path) -> Option<Config> {
        if !path.exists() {
            let fresh = Config::default();
            let _ = fresh.save(path);
            return Some(fresh);
        }
        let Ok(text) = std::fs::read_to_string(path) else {
            return None;
        };
        let Ok(mut cfg) = serde_json::from_str::<Config>(&text) else {
            return None;
        };
        cfg.clamp();
        Some(cfg)
    }

    pub fn save(&self, path: &std::path::Path) -> std::io::Result<()> {
        if let Some(dir) = path.parent() {
            std::fs::create_dir_all(dir)?;
        }
        std::fs::write(path, serde_json::to_string_pretty(self).unwrap_or_default() + "\n")
    }

    fn clamp(&mut self) {
        self.expire_minutes = self.expire_minutes.max(0.0);
        self.max_items = self.max_items.max(1);
        self.settle_delay_ms = self.settle_delay_ms.max(10);
        self.max_item_mb = self.max_item_mb.max(1);
        self.max_total_mb = self.max_total_mb.max(1);
    }

    pub fn mtime(path: &std::path::Path) -> Option<SystemTime> {
        std::fs::metadata(path).ok().and_then(|m| m.modified().ok())
    }
}
