//! qlipboard — a queue-based clipboard for Wayland/Hyprland.
//!
//! Every copy is added to a queue; `qlipboard paste` takes one item off it and
//! pastes it into the focused app. Run `qlipboard daemon` (e.g. with exec-once in
//! hyprland.conf) and bind a key to `qlipboard paste`.

mod clipboard;
mod config;
mod daemon;
mod engine;
mod icon;
mod ipc;
mod item;
mod queue;
mod tray;

use config::config_path;
use ipc::{Envelope, Request};
use std::io::IsTerminal;
use std::process::ExitCode;

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut code = match run(&args) {
        Ok(code) => code,
        Err(msg) => {
            eprintln!("qlipboard: {msg}");
            print_usage();
            2
        }
    };
    if code == 0 {
        code = 0;
    }
    ExitCode::from(code)
}

fn run(args: &[String]) -> Result<u8, String> {
    let Some(first) = args.first() else {
        print_usage();
        return Ok(0);
    };
    let rest = &args[1..];
    let req = match first.as_str() {
        "daemon" => {
            return Ok(daemon::run() as u8);
        }
        "config" => {
            let path = config_path();
            if !path.exists() {
                let _ = config::Config::default().save(&path);
            }
            let status = std::process::Command::new("xdg-open").arg(&path).status();
            if status.map(|s| s.success()).unwrap_or(false) {
                return Ok(0);
            }
            println!("{}", path.display());
            return Ok(0);
        }
        "help" | "--help" | "-h" => {
            print_usage();
            return Ok(0);
        }
        "version" | "--version" | "-V" => {
            println!("qlipboard {}", env!("CARGO_PKG_VERSION"));
            return Ok(0);
        }
        "status" => Request::Status,
        "list" => Request::List,
        "paste" => Request::Paste {
            index: rest.first().and_then(|s| s.parse::<usize>().ok()).map(|n| n.saturating_sub(1)),
        },
        "next" => Request::Next,
        "skip" => Request::Skip,
        "undo" => Request::Undo,
        "hold" => Request::Hold,
        "clear" => Request::Clear,
        "mode" => Request::Mode {
            set: rest.first().cloned(),
        },
        "toggle" => Request::Toggle,
        "all" => Request::PasteAll,
        "pick" => Request::Pick,
        "remove" => Request::Remove {
            index: parse_index(rest)?.saturating_sub(1),
        },
        "front" => Request::Front {
            index: parse_index(rest)?.saturating_sub(1),
        },
        "move" => {
            if rest.len() < 2 {
                return Err("usage: qlipboard move <index> <to>".into());
            }
            let from: usize = rest[0].parse().map_err(|_| "index must be a number")?;
            let to: usize = rest[1].parse().map_err(|_| "position must be a number")?;
            Request::Move {
                index: from.saturating_sub(1),
                to: to.saturating_sub(1),
            }
        }
        other => return Err(format!("unknown command: {other}")),
    };

    // From a hotkey there is no terminal to read the reply in, so the daemon
    // shows a notification instead.
    let flash = !std::io::stdout().is_terminal();
    let env = Envelope { flash, req };
    let reply = ipc::client_send(&env).map_err(|e| e.to_string())?;
    let ok = reply.get("ok").and_then(|v| v.as_bool()).unwrap_or(false);
    let message = reply.get("message").and_then(|v| v.as_str()).unwrap_or("").to_string();

    match reply.get("data") {
        Some(serde_json::Value::Array(items)) if !items.is_empty() => {
            for (i, item) in items.iter().enumerate() {
                let preview = item.get("preview").and_then(|v| v.as_str()).unwrap_or("");
                let kind = item.get("kind").and_then(|v| v.as_str()).unwrap_or("");
                let size = item.get("size").and_then(|v| v.as_str()).unwrap_or("");
                println!("{:3}) {} [{} · {}]", i + 1, preview, kind, size);
            }
        }
        Some(serde_json::Value::Object(map)) if !map.is_empty() => {
            for (k, v) in map {
                println!("{k}: {v}");
            }
        }
        _ => {
            if !message.is_empty() {
                println!("{message}");
            }
        }
    }
    Ok(if ok { 0 } else { 1 })
}

fn parse_index(rest: &[String]) -> Result<usize, String> {
    rest.first()
        .ok_or_else(|| "missing index".into())
        .and_then(|s| s.parse::<usize>().map_err(|_| "index must be a number".into()))
}

fn print_usage() {
    println!(
        "qlipboard {} — queue-based clipboard for Wayland/Hyprland

Usage: qlipboard <command>

Daemon:
  daemon            Run the daemon (put this in hyprland.conf: exec-once = qlipboard daemon)

Queue (bind these to keys, e.g. bindr = SUPER, V, exec, qlipboard paste):
  paste [N]         Paste the next item (or the item at position N) and advance the queue
  next              Advance to the next item without injecting a paste
  hold              Repeat the current item until pressed again
  skip              Drop the next item without pasting it
  undo              Put the last pasted/skipped item back at the front
  all               Paste every text item at once, one per line
  pick              Choose an item from the queue (wofi)

Queue management:
  list              Show the queue in paste order
  status            Show mode, size, hold and enable state
  mode [LIFO|FIFO]  Switch or set the paste order (default LIFO)
  toggle            Turn the queue on or off
  clear             Empty the queue
  remove N          Remove the item at position N (1-based)
  front N           Make the item at position N the next one pasted
  move N M          Move the item at position N to position M

Other:
  config            Open the config file (~/.config/qlipboard/config.json)
  help              This help",
        env!("CARGO_PKG_VERSION")
    );
}
