class Account:
    def __init__(self, owner: str, balance: int = 0) -> None:
        self.owner = owner
        self.balance = balance
        self.open = True

    def close(self) -> int:
        """Closes the account and gives what was on it."""
        left, self.balance, self.open = self.balance, 0, False
        return left


class SavingsAccount(Account):
    def __init__(self, owner: str, balance: int = 0, interest: int = 2) -> None:
        super().__init__(owner, balance)
        self.interest = interest

    def close(self) -> int:
        self.balance += self.balance * self.interest // 100
        return super().close()
