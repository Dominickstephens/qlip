//! Daemon: owns the engine and wires up the clipboard watcher, IPC socket,
//! tray and the periodic tick (settle, expiry, config reload).

use crate::clipboard;
use crate::config::{config_path, Config};
use crate::engine::Engine;
use crate::ipc::{self, Event};
use crate::tray::{Tray, UiState};
use std::sync::mpsc::{channel, RecvTimeoutError};
use std::sync::{Arc, Mutex};
use std::time::Duration;

pub fn run() -> i32 {
    let path = config_path();
    let Some(cfg) = Config::load(&path) else {
        eprintln!("qlipboard: {} exists but could not be parsed; fix or delete it", path.display());
        return 1;
    };

    let (tx, rx) = channel::<Event>();

    if let Err(e) = ipc::spawn_server(&ipc::socket_path(), tx.clone()) {
        eprintln!("qlipboard: {e}");
        if ipc::socket_path().exists() {
            eprintln!("qlipboard: another daemon is probably already running");
        }
        return 1;
    }

    let ui = Arc::new(Mutex::new(UiState::default()));
    let tray = Tray::spawn(ui.clone(), tx.clone());

    let max_item_bytes = cfg.max_item_mb * 1024 * 1024;
    let watch_tx = tx.clone();
    let watch = std::thread::Builder::new()
        .name("qlipboard-watch".into())
        .spawn(move || {
            if let Err(e) = clipboard::watch_clipboard(max_item_bytes, move |cap| {
                let _ = watch_tx.send(Event::Capture(cap));
            }) {
                eprintln!("qlipboard: {e}");
                std::process::exit(1);
            }
        });
    if let Err(e) = watch {
        eprintln!("qlipboard: could not start the clipboard watcher: {e}");
        return 1;
    }

    let mut engine = Engine::new(cfg, tx, ui, tray);
    println!("qlipboard daemon started");

    loop {
        match rx.recv_timeout(Duration::from_millis(200)) {
            Ok(event) => {
                if !engine.handle(event) {
                    break;
                }
                engine.tick();
            }
            Err(RecvTimeoutError::Timeout) => engine.tick(),
            Err(RecvTimeoutError::Disconnected) => break,
        }
    }

    let _ = std::fs::remove_file(ipc::socket_path());
    println!("qlipboard daemon stopped");
    0
}
