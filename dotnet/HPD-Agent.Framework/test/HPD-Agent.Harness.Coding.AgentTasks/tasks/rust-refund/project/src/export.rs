use crate::event::Event;

/// One line for each event: `paid 7 1200`, `refunded 7 1200 30`, `closed`.
pub fn line(event: &Event) -> String {
    match event {
        Event::Paid { order, amount } => format!("paid {order} {amount}"),
        Event::Charged { order, amount } => format!("charged {order} {amount}"),
        Event::Closed => "closed".to_string(),
    }
}

pub fn export(events: &[Event]) -> String {
    events.iter().map(line).collect::<Vec<_>>().join("\n")
}
