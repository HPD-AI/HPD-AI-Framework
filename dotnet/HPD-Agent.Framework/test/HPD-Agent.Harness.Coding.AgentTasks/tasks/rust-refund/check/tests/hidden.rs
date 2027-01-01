use ledger::{balance::*, event::Event, export::*, history::*, parse::parse};

fn events() -> Vec<Event> {
    vec![
        Event::Paid { order: 7, amount: 1200 },
        Event::Charged { order: 7, amount: 1000 },
        Event::Closed,
        Event::Refunded { order: 7, amount: 400, fee: 30 },
        Event::Refunded { order: 9, amount: 50, fee: 0 },
    ]
}

#[test]
fn balances() {
    assert_eq!(1200 - 1000 + 370 + 50, balance(&events()));
}

#[test]
fn costs() {
    assert_eq!(630, cost(&events(), 7));
    assert_eq!(-50, cost(&events(), 9));
}

#[test]
fn goes_there_and_back() {
    assert!(export(&events()).contains("refunded 7 400 30"));
    for event in events() {
        assert_eq!(Ok(event.clone()), parse(&line(&event)));
    }
    assert!(parse("refunded 7 400").is_err());
}

#[test]
fn has_history() {
    assert_eq!(vec![7, 9], orders(&events()));
    assert!(is_valid(&events()));
    assert!(!is_valid(&[Event::Closed, Event::Paid { order: 1, amount: 1 }]));
}
