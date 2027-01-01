import json
import unittest

from shop import discounts, export, invoice
from shop.cart import Cart
from shop.catalog import cheapest
from shop.money import Money


def cart(**counts):
    made = Cart()
    for sku, count in counts.items():
        made.add(sku, count)
    return made


class Hidden(unittest.TestCase):
    def test_lines(self):
        self.assertEqual(Money(8997), cart(pot=3).lines[0].total())
        self.assertEqual(Money(0), Cart().subtotal())

    def test_discounts(self):
        self.assertEqual(Money(125), discounts.book_discount(cart(book=1)))
        self.assertEqual(Money(0), discounts.book_discount(cart(tea=1)))
        self.assertEqual(Money(218), discounts.bulk_discount(cart(tea=10)))

    def test_shipping(self):
        self.assertEqual(Money(495), discounts.shipping(cart(tea=1)))
        self.assertEqual(Money(0), discounts.shipping(cart(pot=2)))
        self.assertEqual(Money(0), discounts.shipping(Cart()))

    def test_invoice(self):
        self.assertEqual(Money(1615), invoice.total(cart(book=1)))
        self.assertEqual("1 x The Book of Tea: 12.45\nDiscount: -1.25\nShipping: 4.95\nTotal: 16.15", invoice.render(cart(book=1)))
        self.assertEqual("2 x Teapot: 59.98\nTotal: 59.98", invoice.render(cart(pot=2)))

    def test_export(self):
        self.assertEqual({"lines": [{"sku": "cup", "count": 1, "price": "7.10"}], "total": "12.05"}, json.loads(export.to_json(cart(cup=1))))

    def test_cheapest(self):
        self.assertEqual("cup", cheapest("kitchen").sku)
