//! The queue itself: a port of the Windows ClipQueue. Items are stored in copy
//! order (oldest first); the mode only decides which end pastes next, so it can
//! be switched at any time without reshuffling.

use crate::item::ClipItem;
use std::time::Instant;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum QueueMode {
    Lifo,
    Fifo,
}

impl QueueMode {
    pub fn label(self) -> &'static str {
        match self {
            QueueMode::Lifo => "LIFO",
            QueueMode::Fifo => "FIFO",
        }
    }
}

pub struct ClipQueue {
    items: Vec<ClipItem>,
    pub mode: QueueMode,
}

impl ClipQueue {
    pub fn new(mode: QueueMode) -> Self {
        ClipQueue { items: Vec::new(), mode }
    }

    pub fn count(&self) -> usize {
        self.items.len()
    }

    /// The item the next paste produces, or None when empty.
    pub fn head(&self) -> Option<&ClipItem> {
        match self.mode {
            QueueMode::Lifo => self.items.last(),
            QueueMode::Fifo => self.items.first(),
        }
    }

    pub fn get(&self, id: u64) -> Option<&ClipItem> {
        self.items.iter().find(|i| i.id == id)
    }

    /// Item at a position in paste order (0 = next).
    pub fn at_paste_position(&self, position: usize) -> Option<&ClipItem> {
        if position >= self.items.len() {
            return None;
        }
        let storage = match self.mode {
            QueueMode::Lifo => self.items.len() - 1 - position,
            QueueMode::Fifo => position,
        };
        self.items.get(storage)
    }

    pub fn add(&mut self, item: ClipItem, max_items: usize, max_total_bytes: u64) {
        self.items.push(item);
        let max_items = max_items.max(1);
        while self.items.len() > max_items {
            self.items.remove(0);
        }
        while self.items.len() > 1 && self.total_bytes() > max_total_bytes {
            self.items.remove(0);
        }
    }

    pub fn remove(&mut self, id: u64) -> bool {
        let n = self.items.len();
        self.items.retain(|i| i.id != id);
        n != self.items.len()
    }

    pub fn contains(&self, id: u64) -> bool {
        self.items.iter().any(|i| i.id == id)
    }

    /// Replace an already-queued item (a coalesced second capture of the same copy).
    pub fn replace(&mut self, old_id: u64, new_item: ClipItem) -> bool {
        let Some(i) = self.items.iter().position(|i| i.id == old_id) else {
            return false;
        };
        self.items[i] = new_item;
        true
    }

    pub fn clear(&mut self) {
        self.items.clear();
    }

    /// Insert an item so that it is the next one pasted.
    pub fn push_head(&mut self, item: ClipItem) {
        match self.mode {
            QueueMode::Lifo => self.items.push(item),
            QueueMode::Fifo => self.items.insert(0, item),
        }
    }

    /// Make an already-queued item the next one pasted.
    pub fn move_to_head(&mut self, id: u64) -> bool {
        let Some(i) = self.items.iter().position(|i| i.id == id) else {
            return false;
        };
        let item = self.items.remove(i);
        self.push_head(item);
        true
    }

    /// Move an already-queued item so that it pastes at the given position (0 = next).
    pub fn move_to_paste_position(&mut self, id: u64, position: usize) -> bool {
        let Some(i) = self.items.iter().position(|i| i.id == id) else {
            return false;
        };
        let item = self.items.remove(i);
        let position = position.min(self.items.len());
        let storage = match self.mode {
            // Storage is in copy order, which is paste order reversed under LIFO.
            QueueMode::Lifo => self.items.len() - position,
            QueueMode::Fifo => position,
        };
        self.items.insert(storage, item);
        true
    }

    /// Drop items queued before the cutoff. Returns how many were dropped.
    pub fn remove_older_than(&mut self, cutoff: Instant) -> usize {
        let n = self.items.len();
        self.items.retain(|i| i.queued_at >= cutoff);
        n - self.items.len()
    }

    pub fn total_bytes(&self) -> u64 {
        self.items.iter().map(|i| i.total_bytes).sum()
    }

    /// Items in the order they will paste under the current mode.
    pub fn in_paste_order(&self) -> Vec<ClipItem> {
        let mut v: Vec<ClipItem> = self.items.clone();
        if self.mode == QueueMode::Lifo {
            v.reverse();
        }
        v
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::item::ClipFormat;
    use std::sync::Arc;
    use std::time::Duration;

    fn item(id: u64, queued_at: Instant) -> ClipItem {
        ClipItem {
            id,
            formats: vec![ClipFormat {
                mime: "text/plain;charset=utf-8".into(),
                data: Arc::new(vec![id as u8]),
            }],
            total_bytes: 1,
            hash: id,
            preview: String::new(),
            kind: crate::item::ClipKind::Text,
            queued_at,
        }
    }

    #[test]
    fn lifo_pastes_newest_first() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        q.add(item(1, t), 50, 1_000_000);
        q.add(item(2, t), 50, 1_000_000);
        assert_eq!(q.head().unwrap().id, 2);
        assert_eq!(
            q.in_paste_order().iter().map(|i| i.id).collect::<Vec<_>>(),
            vec![2, 1]
        );
    }

    #[test]
    fn fifo_pastes_oldest_first() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Fifo);
        q.add(item(1, t), 50, 1_000_000);
        q.add(item(2, t), 50, 1_000_000);
        assert_eq!(q.head().unwrap().id, 1);
        assert_eq!(
            q.in_paste_order().iter().map(|i| i.id).collect::<Vec<_>>(),
            vec![1, 2]
        );
    }

    #[test]
    fn switching_mode_keeps_queue() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        q.add(item(1, t), 50, 1_000_000);
        q.add(item(2, t), 50, 1_000_000);
        q.mode = QueueMode::Fifo;
        assert_eq!(q.head().unwrap().id, 1);
        q.mode = QueueMode::Lifo;
        assert_eq!(q.head().unwrap().id, 2);
    }

    #[test]
    fn max_items_drops_oldest() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        for id in 1..=5 {
            q.add(item(id, t), 3, 1_000_000);
        }
        assert_eq!(q.count(), 3);
        assert_eq!(
            q.in_paste_order().iter().map(|i| i.id).collect::<Vec<_>>(),
            vec![5, 4, 3]
        );
    }

    #[test]
    fn max_total_bytes_drops_oldest_but_keeps_one() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        for id in 1..=5 {
            q.add(item(id, t), 50, 0);
        }
        assert_eq!(q.count(), 1);
        assert_eq!(q.head().unwrap().id, 5);
    }

    #[test]
    fn push_head_respects_mode() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Fifo);
        q.add(item(1, t), 50, 1_000_000);
        q.push_head(item(9, t));
        assert_eq!(q.head().unwrap().id, 9);

        let mut q = ClipQueue::new(QueueMode::Lifo);
        q.add(item(1, t), 50, 1_000_000);
        q.push_head(item(9, t));
        assert_eq!(q.head().unwrap().id, 9);
    }

    #[test]
    fn move_to_paste_position() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        for id in 1..=4 {
            q.add(item(id, t), 50, 1_000_000);
        }
        // Paste order is 4,3,2,1. Move item 4 to paste position 2.
        assert!(q.move_to_paste_position(4, 2));
        assert_eq!(
            q.in_paste_order().iter().map(|i| i.id).collect::<Vec<_>>(),
            vec![3, 2, 4, 1]
        );

        let mut q = ClipQueue::new(QueueMode::Fifo);
        for id in 1..=4 {
            q.add(item(id, t), 50, 1_000_000);
        }
        assert!(q.move_to_paste_position(1, 2));
        assert_eq!(
            q.in_paste_order().iter().map(|i| i.id).collect::<Vec<_>>(),
            vec![2, 3, 1, 4]
        );
    }

    #[test]
    fn move_to_head() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        for id in 1..=4 {
            q.add(item(id, t), 50, 1_000_000);
        }
        assert!(q.move_to_head(1));
        assert_eq!(q.head().unwrap().id, 1);
        assert!(!q.move_to_head(99));
    }

    #[test]
    fn remove_older_than_drops_expired() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        q.add(item(1, t - Duration::from_secs(600)), 50, 1_000_000);
        q.add(item(2, t), 50, 1_000_000);
        assert_eq!(q.remove_older_than(t - Duration::from_secs(60)), 1);
        assert_eq!(q.count(), 1);
        assert_eq!(q.head().unwrap().id, 2);
    }

    #[test]
    fn at_paste_position_and_position_of() {
        let t = Instant::now();
        let mut q = ClipQueue::new(QueueMode::Lifo);
        for id in 1..=3 {
            q.add(item(id, t), 50, 1_000_000);
        }
        assert_eq!(q.at_paste_position(0).unwrap().id, 3);
        assert_eq!(q.at_paste_position(2).unwrap().id, 1);
        assert!(q.at_paste_position(3).is_none());
    }
}
