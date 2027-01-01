from bank.branch import Branch

# What can be typed at the counter, and the method of the account that does it.
ACCOUNT_COMMANDS = {"close": "close"}


def run(branch: Branch, line: str) -> str:
    """Does "close ada" or "end"."""
    command, _, owner = line.partition(" ")
    if command == "end":
        return str(branch.close())
    if command in ACCOUNT_COMMANDS:
        return str(getattr(branch.accounts[owner], ACCOUNT_COMMANDS[command])())
    return "unknown: " + command
