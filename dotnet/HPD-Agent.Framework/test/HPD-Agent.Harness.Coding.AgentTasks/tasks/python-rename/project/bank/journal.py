class Journal:
    """What happened, one line each. After it was closed it takes nothing more."""

    def __init__(self) -> None:
        self.lines: list[str] = []
        self.closed = False

    def write(self, line: str) -> None:
        if self.closed:
            raise ValueError("the journal is closed")
        self.lines.append(line)

    def close(self) -> None:
        self.closed = True
