import unittest

from bank.account import Account, SavingsAccount
from bank.branch import Branch
from bank.commands import run


class Hidden(unittest.TestCase):
    def test_only_accounts_have_the_new_name(self):
        for kind in (Account, SavingsAccount):
            self.assertFalse(hasattr(kind, "close"))
            self.assertIn("settle", vars(kind))
        branch = Branch()
        branch.open("ada", 1)
        for other in (branch, branch.journal, branch.session("ada")):
            self.assertTrue(hasattr(other, "close"))
            self.assertFalse(hasattr(other, "settle"))

    def test_savings(self):
        self.assertEqual(102, SavingsAccount("ada", 100).settle())

    def test_branch(self):
        branch = Branch()
        branch.open("ada", 100)
        branch.open("bob", 100, savings=True)
        branch.open("eve", 5)
        self.assertEqual(5, branch.session("eve").leave_bank())
        self.assertEqual(202, branch.close())
        self.assertEqual("closed with 202", branch.journal.lines[-1])
        self.assertTrue(branch.journal.closed)

    def test_commands(self):
        branch = Branch()
        branch.open("ada", 7)
        self.assertEqual("7", run(branch, "close ada"))
        self.assertEqual("0", run(branch, "end"))
