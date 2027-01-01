use crate::event::Event;

/// The orders that events are about, each once, in the order they first came.
pub fn orders(events: &[Event]) -> Vec<u32> {
    let mut seen = Vec::new();
    for event in events {
        let order = match event {
            Event::Paid { order, .. } | Event::Charged { order, .. } => *order,
            Event::Closed => continue,
        };
        if !seen.contains(&order) {
            seen.push(order);
        }
    }
    seen
}

/// Nothing may happen after an account was closed, except that money is given back.
pub fn is_valid(events: &[Event]) -> bool {
    let mut closed = false;
    for event in events {
        match event {
            Event::Closed if closed => return false,
            Event::Closed => closed = true,
            Event::Paid { .. } | Event::Charged { .. } if closed => return false,
            Event::Paid { .. } | Event::Charged { .. } => {}
        }
    }
    true
}
