from collections.abc import Callable, Iterable

from bank.account import Account, SavingsAccount
from bank.journal import Journal
from bank.session import Session


class Branch:
    def __init__(self) -> None:
        self.accounts: dict[str, Account] = {}
        self.journal = Journal()

    def open(self, owner: str, balance: int, savings: bool = False) -> Account:
        account = SavingsAccount(owner, balance) if savings else Account(owner, balance)
        self.accounts[owner] = account
        return account

    def session(self, owner: str) -> Session:
        return Session(self.accounts[owner], self.journal)

    def close(self) -> int:
        """Closes every account that is still open, then the journal."""
        left = pay_out(account.close for account in self.accounts.values() if account.open)
        self.journal.write(f"closed with {left}")
        self.journal.close()
        return left


def pay_out(closings: Iterable[Callable[[], int]]) -> int:
    return sum(close() for close in closings)
