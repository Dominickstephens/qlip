//! The StatusNotifierItem tray (Waybar and friends). Left-click opens the
//! picker; the menu mirrors the Windows panel's actions.

use crate::config::config_path;
use crate::icon;
use crate::ipc::{Event, Request};
use crate::queue::QueueMode;
use ksni::blocking::{Handle, TrayMethods};
use ksni::menu::{CheckmarkItem, MenuItem, RadioGroup, RadioItem, StandardItem};
use ksni::{Icon, ToolTip};
use ksni::Tray as TrayTrait;
use std::sync::mpsc::Sender;
use std::sync::{Arc, Mutex};

#[derive(Clone, Debug)]
pub struct UiState {
    pub enabled: bool,
    pub mode: QueueMode,
    pub hold: bool,
    pub count: usize,
    pub next_preview: String,
    pub can_undo: bool,
}

impl Default for UiState {
    fn default() -> Self {
        UiState {
            enabled: true,
            mode: QueueMode::Lifo,
            hold: false,
            count: 0,
            next_preview: String::new(),
            can_undo: false,
        }
    }
}

pub struct Tray {
    state: Arc<Mutex<UiState>>,
    tx: Sender<Event>,
}

fn cmd(tx: &Sender<Event>, req: Request) -> Box<dyn Fn(&mut Tray) + Send> {
    let tx = tx.clone();
    Box::new(move |_tray: &mut Tray| {
        let _ = tx.send(Event::Command(
            crate::ipc::Envelope { flash: true, req: req.clone() },
            std::sync::mpsc::channel().0,
        ));
    })
}

impl Tray {
    pub fn spawn(state: Arc<Mutex<UiState>>, tx: Sender<Event>) -> Option<Handle<Tray>> {
        let tray = Tray { state, tx };
        match tray.spawn() {
            Ok(handle) => Some(handle),
            Err(e) => {
                eprintln!("qlipboard: tray unavailable ({e}); continuing without it");
                None
            }
        }
    }

    fn snapshot(&self) -> UiState {
        self.state.lock().map(|s| s.clone()).unwrap_or_default()
    }
}

impl TrayTrait for Tray {
    fn id(&self) -> String {
        "qlipboard".into()
    }

    fn title(&self) -> String {
        "qlipboard".into()
    }

    fn icon_pixmap(&self) -> Vec<Icon> {
        let s = self.snapshot();
        vec![Icon {
            width: icon::SIZE as i32,
            height: icon::SIZE as i32,
            data: icon::render(s.enabled, s.mode, s.hold, s.count),
        }]
    }

    fn tool_tip(&self) -> ToolTip {
        let s = self.snapshot();
        ToolTip {
            icon_name: String::new(),
            icon_pixmap: Vec::new(),
            title: "qlipboard".into(),
            description: if !s.enabled {
                "queue is off".into()
            } else if s.hold {
                format!("hold — {} queued, repeating \"{}\"", s.count, s.next_preview)
            } else {
                format!("{} queued — next: {}", s.count, s.next_preview)
            },
        }
    }

    fn activate(&mut self, _x: i32, _y: i32) {
        // Left click: show the picker.
        let _ = self.tx.send(Event::Command(
            crate::ipc::Envelope { flash: false, req: Request::Pick },
            std::sync::mpsc::channel().0,
        ));
    }

    fn menu(&self) -> Vec<MenuItem<Tray>> {
        let s = self.snapshot();
        let tx = &self.tx;
        vec![
            StandardItem {
                label: if s.enabled {
                    format!("{} queued — next: {}", s.count, s.next_preview)
                } else {
                    "queue is off".into()
                },
                enabled: false,
                ..Default::default()
            }
            .into(),
            MenuItem::Separator,
            CheckmarkItem {
                label: "Queue enabled".into(),
                checked: s.enabled,
                activate: cmd(tx, Request::Toggle),
                ..Default::default()
            }
            .into(),
            RadioGroup {
                selected: match s.mode {
                    QueueMode::Lifo => 0,
                    QueueMode::Fifo => 1,
                },
                select: {
                    let tx = tx.clone();
                    Box::new(move |_: &mut Tray, index: usize| {
                        let set = match index {
                            0 => "LIFO",
                            _ => "FIFO",
                        };
                        let _ = tx.send(Event::Command(
                            crate::ipc::Envelope { flash: true, req: Request::Mode { set: Some(set.into()) } },
                            std::sync::mpsc::channel().0,
                        ));
                    })
                },
                options: vec![
                    RadioItem { label: "LIFO (newest pastes first)".into(), ..Default::default() },
                    RadioItem { label: "FIFO (oldest pastes first)".into(), ..Default::default() },
                ],
            }
            .into(),
            CheckmarkItem {
                label: "Hold (repeat current item)".into(),
                checked: s.hold,
                activate: cmd(tx, Request::Hold),
                ..Default::default()
            }
            .into(),
            MenuItem::Separator,
            StandardItem {
                label: "Paste next".into(),
                activate: cmd(tx, Request::Paste { index: None }),
                ..Default::default()
            }
            .into(),
            StandardItem {
                label: "Pick from queue…".into(),
                activate: cmd(tx, Request::Pick),
                ..Default::default()
            }
            .into(),
            StandardItem {
                label: "Paste all (text only)".into(),
                activate: cmd(tx, Request::PasteAll),
                ..Default::default()
            }
            .into(),
            MenuItem::Separator,
            StandardItem {
                label: "Skip next".into(),
                enabled: s.count > 0,
                activate: cmd(tx, Request::Skip),
                ..Default::default()
            }
            .into(),
            StandardItem {
                label: "Undo last paste".into(),
                enabled: s.can_undo,
                activate: cmd(tx, Request::Undo),
                ..Default::default()
            }
            .into(),
            StandardItem {
                label: "Clear queue".into(),
                enabled: s.count > 0,
                activate: cmd(tx, Request::Clear),
                ..Default::default()
            }
            .into(),
            MenuItem::Separator,
            StandardItem {
                label: "Open config file".into(),
                activate: Box::new(|_: &mut Tray| {
                    std::thread::spawn(|| {
                        let _ = std::process::Command::new("xdg-open")
                            .arg(config_path())
                            .spawn();
                    });
                }),
                ..Default::default()
            }
            .into(),
            StandardItem {
                label: "Quit".into(),
                activate: {
                    let tx = tx.clone();
                    Box::new(move |_: &mut Tray| {
                        let _ = tx.send(Event::Shutdown);
                    })
                },
                ..Default::default()
            }
            .into(),
        ]
    }
}
