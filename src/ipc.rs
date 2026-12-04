//! IPC between the CLI and the daemon: a Unix socket speaking one JSON line
//! per request and one JSON line per response.

use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::io::Write;
use std::os::unix::net::UnixStream;
use std::path::PathBuf;
use std::sync::mpsc::Sender;
use std::{io, io::BufRead};

#[derive(Serialize, Deserialize, Debug, Clone)]
#[serde(tag = "cmd", rename_all = "kebab-case")]
pub enum Request {
    Status,
    List,
    /// Inject a paste of the next item (or the one at the given position).
    #[serde(rename_all = "camelCase")]
    Paste { index: Option<usize> },
    /// Advance to the next item without injecting a paste.
    Next,
    Skip,
    Undo,
    Hold,
    Clear,
    /// Set ("LIFO"/"FIFO") or toggle the mode.
    #[serde(rename_all = "camelCase")]
    Mode { set: Option<String> },
    /// Turn the queue on/off.
    Toggle,
    PasteAll,
    /// Show the picker.
    Pick,
    #[serde(rename_all = "camelCase")]
    Remove { index: usize },
    /// Make the item at this position the next one pasted.
    #[serde(rename_all = "camelCase")]
    Front { index: usize },
    /// Move the item at this position to another position (0 = next).
    #[serde(rename_all = "camelCase")]
    Move { index: usize, to: usize },
}

#[derive(Serialize, Deserialize, Debug)]
pub struct Envelope {
    /// True when the request comes from a hotkey: the daemon shows feedback
    /// notifications for commands that change what is next.
    #[serde(default)]
    pub flash: bool,
    #[serde(flatten)]
    pub req: Request,
}

#[derive(Debug)]
pub enum Event {
    Capture(crate::clipboard::Capture),
    Command(Envelope, Sender<Value>),
    PickResult(usize),
    Shutdown,
}

pub fn socket_path() -> PathBuf {
    let dir = std::env::var_os("XDG_RUNTIME_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("/tmp"));
    dir.join("qlipboard.sock")
}

/// CLI side: send one request, return the response value.
pub fn client_send(env: &Envelope) -> Result<Value, String> {
    let mut stream = UnixStream::connect(socket_path())
        .map_err(|_| format!("cannot reach the qlipboard daemon (is `qlipboard daemon` running?)"))?;
    let mut line = serde_json::to_string(env).unwrap();
    line.push('\n');
    stream
        .write_all(line.as_bytes())
        .map_err(|e| format!("socket write failed: {e}"))?;
    let mut buf = String::new();
    let mut reader = io::BufReader::new(stream);
    reader
        .read_line(&mut buf)
        .map_err(|e| format!("socket read failed: {e}"))?;
    serde_json::from_str(&buf).map_err(|_| "the daemon sent a malformed response".into())
}

/// Daemon side: accept loop, one thread per connection.
pub fn spawn_server(path: &std::path::Path, tx: Sender<Event>) -> Result<(), String> {
    let _ = std::fs::remove_file(path);
    let listener = std::os::unix::net::UnixListener::bind(path)
        .map_err(|e| format!("cannot bind {}: {e}", path.display()))?;
    std::thread::Builder::new()
        .name("qlipboard-ipc".into())
        .spawn(move || {
            for stream in listener.incoming() {
                let Ok(stream) = stream else { continue };
                let tx = tx.clone();
                std::thread::spawn(move || {
                    let Ok(clone) = stream.try_clone() else { return };
                    let mut reader = io::BufReader::new(clone);
                    let mut line = String::new();
                    if reader.read_line(&mut line).unwrap_or(0) == 0 {
                        return;
                    }
                    if let Ok(env) = serde_json::from_str::<Envelope>(&line) {
                        let (reply_tx, reply_rx) = std::sync::mpsc::channel::<Value>();
                        if tx.send(Event::Command(env, reply_tx)).is_ok() {
                            if let Ok(reply) = reply_rx.recv_timeout(std::time::Duration::from_secs(5)) {
                                let mut out = serde_json::to_string(&reply).unwrap_or_default();
                                out.push('\n');
                                if let Ok(mut w) = stream.try_clone() {
                                    let _ = w.write_all(out.as_bytes());
                                }
                            }
                        }
                    }
                });
            }
        })
        .map_err(|e| format!("ipc thread spawn failed: {e}"))?;
    Ok(())
}
