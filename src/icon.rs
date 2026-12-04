//! The tray icon: a stack of cards with the number of queued items on the
//! front card. Blue in LIFO, green in FIFO, amber while holding, grey when off.
//! Drawn in code into an ARGB32 pixmap (network byte order).

use crate::queue::QueueMode;

pub const SIZE: usize = 32;

#[derive(Clone, Copy)]
struct Rgba(u8, u8, u8, u8);

const BLUE: Rgba = Rgba(255, 59, 130, 246);
const GREEN: Rgba = Rgba(255, 34, 197, 94);
const AMBER: Rgba = Rgba(255, 245, 158, 11);
const GREY: Rgba = Rgba(255, 107, 114, 128);
const WHITE: Rgba = Rgba(255, 255, 255, 255);
const DARK: Rgba = Rgba(255, 21, 27, 35);

/// 3x5 pixel font for the digits 0-9.
const DIGITS: [&[u8]; 10] = [
    &[1, 1, 1, 1, 0, 1, 1, 0, 1, 1, 0, 1, 1, 1, 1],
    &[0, 1, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1],
    &[1, 1, 1, 0, 0, 1, 1, 1, 1, 1, 0, 0, 1, 1, 1],
    &[1, 1, 1, 0, 0, 1, 0, 1, 1, 0, 0, 1, 1, 1, 1],
    &[1, 0, 1, 1, 0, 1, 1, 1, 1, 0, 0, 1, 0, 0, 1],
    &[1, 1, 1, 1, 0, 0, 1, 1, 1, 0, 0, 1, 1, 1, 1],
    &[1, 1, 1, 1, 0, 0, 1, 1, 1, 1, 0, 1, 1, 1, 1],
    &[1, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1],
    &[1, 1, 1, 1, 0, 1, 1, 1, 1, 1, 0, 1, 1, 1, 1],
    &[1, 1, 1, 1, 0, 1, 1, 1, 1, 0, 0, 1, 1, 1, 1],
];

struct Canvas {
    data: Vec<u8>,
}

impl Canvas {
    fn new() -> Self {
        Canvas { data: vec![0; SIZE * SIZE * 4] }
    }

    fn pixel(&mut self, x: usize, y: usize, c: &Rgba) {
        if x >= SIZE || y >= SIZE {
            return;
        }
        let i = (y * SIZE + x) * 4;
        self.data[i] = c.0;
        self.data[i + 1] = c.1;
        self.data[i + 2] = c.2;
        self.data[i + 3] = c.3;
    }

    fn rect(&mut self, x0: usize, y0: usize, w: usize, h: usize, c: &Rgba) {
        for y in y0..y0 + h {
            for x in x0..x0 + w {
                self.pixel(x, y, c);
            }
        }
    }

    /// Rounded card with a thin lighter edge on top.
    fn card(&mut self, x0: usize, y0: usize, w: usize, h: usize, c: &Rgba) {
        self.rect(x0, y0 + 1, w, h - 2, c);
        self.rect(x0 + 1, y0, w - 2, 1, c);
        self.rect(x0 + 1, y0 + h - 1, w - 2, 1, c);
        // highlight edge
        let edge = Rgba(c.0, c.1.saturating_add(40), c.2.saturating_add(40), 255);
        self.rect(x0 + 1, y0, w - 2, 1, &edge);
    }

    fn digit(&mut self, d: usize, x0: usize, y0: usize, scale: usize, c: &Rgba) {
        let font = DIGITS[d % 10];
        for gy in 0..5 {
            for gx in 0..3 {
                if font[gy * 3 + gx] == 1 {
                    self.rect(x0 + gx * scale, y0 + gy * scale, scale, scale, c);
                }
            }
        }
    }
}

/// Render the icon as the ksni pixmap bytes (ARGB32, network byte order).
pub fn render(enabled: bool, mode: QueueMode, hold: bool, count: usize) -> Vec<u8> {
    let mut cv = Canvas::new();
    let color = if !enabled {
        GREY
    } else if hold {
        AMBER
    } else if mode == QueueMode::Fifo {
        GREEN
    } else {
        BLUE
    };

    if !enabled {
        // A single grey card, no number: the queue is empty by definition.
        cv.card(6, 12, 20, 14, &color);
        return cv.data;
    }

    // Stack of cards: grows to three as the queue fills.
    let cards = match count {
        0 => 1,
        1 | 2 => count.min(2),
        _ => 3,
    };
    let (w, h) = (18usize, 13usize);
    for i in (1..=cards).rev() {
        let off = (i - 1) * 4;
        let shade = if i == cards {
            color
        } else {
            let f = 1.0 - 0.18 * (cards - i) as f32;
            Rgba(
                color.0,
                (color.1 as f32 * f) as u8,
                (color.2 as f32 * f) as u8,
                color.3,
            )
        };
        cv.card(5 + off, 16 - off, w, h, &shade);
    }

    // Number of queued items on the front card.
    if count > 0 {
        let d = count.min(9);
        cv.digit(d, 13, 19, 2, &WHITE);
    }

    // A thin dark base so the stack reads as sitting on something.
    cv.rect(4, 29, 24, 1, &DARK);
    cv.data
}
