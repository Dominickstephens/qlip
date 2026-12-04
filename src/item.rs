//! One clipboard capture: every MIME type the source app offered, with its bytes.

use std::sync::Arc;
use std::time::Instant;

pub type Bytes = Arc<Vec<u8>>;

/// MIME types wl-clipboard-rs adds automatically when serving text. They are
/// dropped on capture when a canonical text type is present, so that our own
/// serves do not look like new copies of different content.
pub const EXTRA_TEXT_MIMES: &[&str] = &[
    "text/plain;charset=utf-8",
    "text/plain",
    "STRING",
    "UTF8_STRING",
    "TEXT",
];

pub const PASSWORD_HINT_MIME: &str = "x-kde-passwordManagerHint";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ClipKind {
    Text,
    Image,
    Files,
    Other,
}

impl ClipKind {
    pub fn label(self) -> &'static str {
        match self {
            ClipKind::Text => "text",
            ClipKind::Image => "image",
            ClipKind::Files => "files",
            ClipKind::Other => "other",
        }
    }
}

#[derive(Clone, Debug)]
pub struct ClipFormat {
    pub mime: String,
    pub data: Bytes,
}

#[derive(Clone, Debug)]
pub struct ClipItem {
    pub id: u64,
    pub formats: Vec<ClipFormat>,
    pub total_bytes: u64,
    pub hash: u64,
    pub preview: String,
    pub kind: ClipKind,
    pub queued_at: Instant,
}

impl ClipItem {
    pub fn new(id: u64, mut formats: Vec<ClipFormat>) -> Self {
        formats.retain(|f| f.mime != PASSWORD_HINT_MIME);
        formats.sort_by(|a, b| a.mime.cmp(&b.mime));
        formats.dedup_by(|a, b| a.mime == b.mime);
        let total_bytes = formats.iter().map(|f| f.data.len() as u64).sum();
        ClipItem {
            id,
            hash: hash_formats(&formats),
            preview: make_preview(&formats),
            kind: detect_kind(&formats),
            formats,
            total_bytes,
            queued_at: Instant::now(),
        }
    }

    /// A plain-text rendering, used by paste-all and previews.
    pub fn text(&self) -> Option<String> {
        best_text_format(&self.formats)
            .map(|f| String::from_utf8_lossy(&f.data).into_owned())
    }

    pub fn size_label(&self) -> String {
        let b = self.total_bytes;
        if b < 1024 {
            format!("{b} B")
        } else if b < 1024 * 1024 {
            format!("{:.1} KB", b as f64 / 1024.0)
        } else {
            format!("{:.1} MB", b as f64 / (1024.0 * 1024.0))
        }
    }
}

/// FNV-1a over every format's MIME and bytes. Plain-text alias MIME types
/// (UTF8_STRING, STRING, TEXT, text/plain…) that carry the same bytes as the
/// item's first text format hash as one "$text" marker instead, because
/// wl-clipboard-rs adds and removes those aliases freely when the clipboard
/// changes hands. Without this, an echo of our own serve would not match.
pub fn hash_formats(formats: &[ClipFormat]) -> u64 {
    let text_data = formats.iter().find(|f| is_text_mime(&f.mime)).map(|f| f.data.clone());
    let mut h: u64 = 0xcbf29ce484222325;
    let mut text_hashed = false;
    // Text formats first (aliases normalized), then binary formats, so that
    // the order of hash inputs does not depend on the aliases present.
    for f in formats.iter().filter(|f| is_text_mime(&f.mime)) {
        if Some(&f.data) == text_data.as_ref() {
            if !text_hashed {
                h = hash_bytes(h, b"$text\xff");
                h = hash_bytes(h, &f.data);
                text_hashed = true;
            }
        } else {
            h = hash_bytes(h, f.mime.as_bytes());
            h = hash_bytes(h, &[0xff]);
            h = hash_bytes(h, &f.data);
        }
    }
    for f in formats.iter().filter(|f| !is_text_mime(&f.mime)) {
        h = hash_bytes(h, f.mime.as_bytes());
        h = hash_bytes(h, &[0xff]);
        h = hash_bytes(h, &f.data);
    }
    h
}

fn hash_bytes(mut h: u64, bytes: &[u8]) -> u64 {
    for &b in bytes {
        h ^= b as u64;
        h = h.wrapping_mul(0x100000001b3);
    }
    h
}

/// wl-clipboard-rs (like wl-copy) offers extra plain-text aliases of the first
/// text format when serving; the hash normalizes them away (see hash_formats).


pub fn is_text_mime(mime: &str) -> bool {
    matches!(mime, "TEXT" | "STRING" | "UTF8_STRING" | "COMPOUND_TEXT")
        || mime.starts_with("text/")
        || mime.contains("json")
        || mime.ends_with("script")
        || mime.ends_with("xml")
        || mime.ends_with("yaml")
        || mime.ends_with("csv")
}

fn best_text_format(formats: &[ClipFormat]) -> Option<&ClipFormat> {
    let rank = |mime: &str| match mime {
        "text/plain;charset=utf-8" => 0,
        "text/plain" => 1,
        "UTF8_STRING" => 2,
        m if m.starts_with("text/") => 3,
        _ => 4,
    };
    formats
        .iter()
        .filter(|f| is_text_mime(&f.mime))
        .min_by_key(|f| rank(&f.mime))
}

fn detect_kind(formats: &[ClipFormat]) -> ClipKind {
    if formats.iter().any(|f| {
        f.mime == "x-special/gnome-copied-files" || f.mime == "text/uri-list" || f.mime == "text/x-uri-list"
    }) {
        return ClipKind::Files;
    }
    if formats.iter().any(|f| f.mime.starts_with("image/")) {
        return ClipKind::Image;
    }
    if formats.iter().any(|f| is_text_mime(&f.mime)) {
        return ClipKind::Text;
    }
    ClipKind::Other
}

fn make_preview(formats: &[ClipFormat]) -> String {
    let Some(text) = best_text_format(formats).map(|f| String::from_utf8_lossy(&f.data).into_owned()) else {
        let f = formats.first();
        return f.map(|f| f.mime.clone()).unwrap_or_default();
    };
    let first_line = text.lines().next().unwrap_or("");
    let mut s: String = first_line.chars().take(80).collect();
    if s.chars().count() == 80 {
        s.push('…');
    }
    s
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fmt(mime: &str, data: &[u8]) -> ClipFormat {
        ClipFormat {
            mime: mime.to_string(),
            data: Arc::new(data.to_vec()),
        }
    }

    #[test]
    fn kind_detection() {
        assert_eq!(ClipItem::new(1, vec![fmt("image/png", b"xx")]).kind, ClipKind::Image);
        assert_eq!(ClipItem::new(2, vec![fmt("text/plain;charset=utf-8", b"hi")]).kind, ClipKind::Text);
        assert_eq!(ClipItem::new(3, vec![fmt("text/uri-list", b"file:///x")]).kind, ClipKind::Files);
        assert_eq!(ClipItem::new(4, vec![fmt("application/octet-stream", b"yy")]).kind, ClipKind::Other);
    }

    #[test]
    fn text_aliases_hash_the_same() {
        let plain = ClipItem::new(1, vec![fmt("text/plain;charset=utf-8", b"hello")]);
        let aliased = ClipItem::new(2, vec![
            fmt("STRING", b"hello"),
            fmt("TEXT", b"hello"),
            fmt("UTF8_STRING", b"hello"),
            fmt("text/plain", b"hello"),
            fmt("text/plain;charset=utf-8", b"hello"),
        ]);
        assert_eq!(plain.hash, aliased.hash);
    }

    #[test]
    fn image_plus_text_echo_hashes_the_same() {
        let served = ClipItem::new(1, vec![fmt("image/png", b"pngdata"), fmt("text/plain;charset=utf-8", b"txt")]);
        let echo = ClipItem::new(2, vec![
            fmt("image/png", b"pngdata"),
            fmt("STRING", b"txt"),
            fmt("TEXT", b"txt"),
            fmt("UTF8_STRING", b"txt"),
            fmt("text/plain", b"txt"),
            fmt("text/plain;charset=utf-8", b"txt"),
        ]);
        assert_eq!(served.hash, echo.hash);
    }

    #[test]
    fn html_with_different_text_hashes_with_mime() {
        let served = ClipItem::new(1, vec![fmt("text/html", b"<b>hi</b>"), fmt("text/plain;charset=utf-8", b"hi")]);
        let echo = ClipItem::new(2, vec![
            fmt("STRING", b"<b>hi</b>"),
            fmt("TEXT", b"<b>hi</b>"),
            fmt("UTF8_STRING", b"<b>hi</b>"),
            fmt("text/html", b"<b>hi</b>"),
            fmt("text/plain", b"<b>hi</b>"),
            fmt("text/plain;charset=utf-8", b"hi"),
        ]);
        assert_eq!(served.hash, echo.hash);
        let other = ClipItem::new(3, vec![fmt("text/html", b"<i>hi</i>"), fmt("text/plain;charset=utf-8", b"hi")]);
        assert_ne!(served.hash, other.hash);
    }

    #[test]
    fn hash_distinguishes_content() {
        let a = ClipItem::new(1, vec![fmt("text/plain;charset=utf-8", b"aaa")]);
        let b = ClipItem::new(2, vec![fmt("text/plain;charset=utf-8", b"bbb")]);
        let c = ClipItem::new(3, vec![fmt("text/plain;charset=utf-8", b"aaa")]);
        assert_ne!(a.hash, b.hash);
        assert_eq!(a.hash, c.hash);
    }

    #[test]
    fn preview_truncates_and_takes_first_line() {
        let long = "x".repeat(200);
        let item = ClipItem::new(1, vec![fmt("text/plain;charset=utf-8", format!("first\n{long}").as_bytes())]);
        assert!(item.preview.starts_with("first"));
        assert!(item.preview.chars().count() <= 81);
    }
}
