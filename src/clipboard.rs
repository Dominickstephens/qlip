//! Wayland clipboard integration: watch for copies (wlr-data-control) and
//! serve queued items back onto the clipboard.

use crate::item::{ClipFormat, ClipItem, PASSWORD_HINT_MIME};
use std::io::Read;
use std::sync::Arc;
use wl_clipboard_rs::{
    copy::{self, MimeSource, MimeType, Source},
    paste::Seat as WatchSeat,
    watch::{self, ClipboardEvent},
};

/// Reads every offered MIME type into memory, honouring the per-item cap.
/// Returns None if the content is secret (a password manager hint) or empty.
#[derive(Debug)]
pub enum Capture {
    Item(Vec<ClipFormat>),
    Secret,
    Empty,
    Oversize,
}

pub fn watch_clipboard<F>(max_item_bytes: u64, mut on_capture: F) -> Result<(), String>
where
    F: FnMut(Capture) + Send + 'static,
{
    let mut watcher = watch::Watcher::new(watch::ClipboardType::Regular, WatchSeat::Unspecified)
        .map_err(|e| format!("clipboard watch unavailable: {e} (is this a Wayland session?)"))?;

    let mut first = true;
    loop {
        let event = match watcher.next_event() {
            Ok(Some(e)) => e,
            Ok(None) => return Ok(()), // cancelled
            Err(e) => return Err(format!("watch error: {e}")),
        };
        // The first event reports the selection as it already is; the queue
        // starts empty and must not swallow what is on the clipboard.
        if first {
            first = false;
            continue;
        }
        match event {
            ClipboardEvent::Changed { mime_types, mut offer, .. } => {
                if mime_types.is_empty() {
                    on_capture(Capture::Empty);
                    continue;
                }
                // Password managers mark their copies; qlipboard leaves them alone.
                if mime_types.iter().any(|m| m == PASSWORD_HINT_MIME) {
                    if let Ok(mut r) = offer.receive(PASSWORD_HINT_MIME) {
                        let mut hint = String::new();
                        if r.read_to_string(&mut hint).is_ok() && hint.trim() == "secret" {
                            on_capture(Capture::Secret);
                            continue;
                        }
                    }
                }
                let mut formats: Vec<ClipFormat> = Vec::new();
                let mut oversize = false;
                for mime in &mime_types {
                    if mime == PASSWORD_HINT_MIME {
                        continue;
                    }
                    let Ok(mut reader) = offer.receive(mime) else { continue };
                    let mut data = Vec::new();
                    let mut buf = [0u8; 65536];
                    loop {
                        match reader.read(&mut buf) {
                            Ok(0) => break,
                            Ok(n) => {
                                data.extend_from_slice(&buf[..n]);
                                if data.len() as u64 > max_item_bytes {
                                    oversize = true;
                                    break;
                                }
                            }
                            Err(_) => break,
                        }
                    }
                    if !data.is_empty() {
                        formats.push(ClipFormat { mime: mime.clone(), data: Arc::new(data) });
                    }
                }
                if oversize {
                    on_capture(Capture::Oversize);
                } else if formats.is_empty() {
                    on_capture(Capture::Empty);
                } else {
                    on_capture(Capture::Item(formats));
                }
            }
            ClipboardEvent::Cleared { .. } => on_capture(Capture::Empty),
        }
    }
}

/// Serves an item on the clipboard. Returns when the copy has been prepared;
/// the actual serving happens on its own thread and ends as soon as any other
/// app takes the clipboard over.
pub fn serve_item(item: &ClipItem) -> Result<(), String> {
    let mut opts = copy::Options::new();
    opts.foreground(true);
    let sources: Vec<MimeSource> = item
        .formats
        .iter()
        .map(|f| MimeSource {
            source: Source::Bytes(f.data.as_ref().clone().into_boxed_slice()),
            mime_type: MimeType::Specific(f.mime.clone()),
        })
        .collect();
    let prepared = opts
        .prepare_copy_multi(sources)
        .map_err(|e| format!("clipboard serve failed: {e}"))?;
    std::thread::Builder::new()
        .name("qlipboard-serve".into())
        .spawn(move || {
            let _ = prepared.serve();
        })
        .map_err(|e| format!("serve thread spawn failed: {e}"))?;
    Ok(())
}

/// Serves plain text as a one-off (used by paste-all).
pub fn serve_text(text: String) -> Result<(), String> {
    let mut opts = copy::Options::new();
    opts.foreground(true);
    let prepared = opts
        .prepare_copy_multi(vec![MimeSource {
            source: Source::Bytes(text.into_bytes().into_boxed_slice()),
            mime_type: MimeType::Specific("text/plain;charset=utf-8".into()),
        }])
        .map_err(|e| format!("clipboard serve failed: {e}"))?;
    std::thread::Builder::new()
        .name("qlipboard-serve".into())
        .spawn(move || {
            let _ = prepared.serve();
        })
        .map_err(|e| format!("serve thread spawn failed: {e}"))?;
    Ok(())
}

/// Empties the clipboard (used when the last queued item is removed).
pub fn clear_clipboard() -> Result<(), String> {
    copy::clear(copy::ClipboardType::Regular, copy::Seat::All)
        .map_err(|e| format!("clipboard clear failed: {e}"))
}
