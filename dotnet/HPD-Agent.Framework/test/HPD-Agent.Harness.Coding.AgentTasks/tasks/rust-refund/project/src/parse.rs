use crate::event::Event;

/// Reads what `export::line` wrote.
pub fn parse(line: &str) -> Result<Event, String> {
    let words: Vec<&str> = line.split_whitespace().collect();
    let number = |at: usize| -> Result<u64, String> {
        words.get(at).ok_or(format!("too short: {line}"))?.parse().map_err(|_| format!("not a number: {line}"))
    };
    match words.first() {
        Some(&"paid") => Ok(Event::Paid { order: number(1)? as u32, amount: number(2)? }),
        Some(&"charged") => Ok(Event::Charged { order: number(1)? as u32, amount: number(2)? }),
        Some(&"closed") => Ok(Event::Closed),
        _ => Err(format!("unknown: {line}")),
    }
}
