import unittest

from shop.cart import Cart
from shop.money import Money


class CartTests(unittest.TestCase):
    def test_subtotal(self):
        cart = Cart()
        cart.add("tea", 2)
        cart.add("cup")
        self.assertEqual(Money.of("15.80"), cart.subtotal())


if __name__ == "__main__":
    unittest.main()
