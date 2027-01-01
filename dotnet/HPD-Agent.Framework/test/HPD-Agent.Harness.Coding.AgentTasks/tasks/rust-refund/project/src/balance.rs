use crate::event::Event;

/// What is on the account: what was paid minus what was charged. A refund gives its amount back, without the fee.
pub fn balance(events: &[Event]) -> i64 {
    events
        .iter()
        .map(|event| match event {
            Event::Paid { amount, .. } => *amount as i64,
            Event::Charged { amount, .. } => -(*amount as i64),
            Event::Closed => 0,
        })
        .sum()
}

/// What an order cost in the end.
pub fn cost(events: &[Event], wanted: u32) -> i64 {
    let mut cost = 0;
    for event in events {
        match event {
            Event::Charged { order, amount } if *order == wanted => cost += *amount as i64,
            Event::Paid { .. } | Event::Charged { .. } | Event::Closed => {}
        }
    }
    cost
}
