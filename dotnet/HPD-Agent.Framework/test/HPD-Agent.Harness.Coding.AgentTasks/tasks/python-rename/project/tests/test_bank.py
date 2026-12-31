import unittest

from bank.branch import Branch


class BankTests(unittest.TestCase):
    def test_a_customer_leaves(self):
        branch = Branch()
        branch.open("ada", 100)
        self.assertEqual(100, branch.session("ada").leave_bank())
        self.assertEqual(["ada left with 100"], branch.journal.lines)
