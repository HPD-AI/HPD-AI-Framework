from bank.account import Account
from bank.journal import Journal


class Session:
    """What one customer does at the counter."""

    def __init__(self, account: Account, journal: Journal) -> None:
        self.account = account
        self.journal = journal

    def leave_bank(self) -> int:
        left = self.account.close()
        self.journal.write(f"{self.account.owner} left with {left}")
        return left

    def close(self) -> None:
        self.journal.close()
