/// What happened to an account. Amounts are in cents.
#[derive(Debug, Clone, PartialEq)]
pub enum Event {
    Paid { order: u32, amount: u64 },
    Charged { order: u32, amount: u64 },
    /// Money given back for an order, with what the bank kept of it.
    Refunded { order: u32, amount: u64, fee: u64 },
    Closed,
}
