import json

from shop.cart import Cart
from shop.invoice import total


def to_json(cart: Cart) -> str:
    """The cart for the warehouse, which wants amounts as text with two decimals."""
    return json.dumps(
        {
            "lines": [
                {"sku": line.product.sku, "count": line.count, "price": "%.2f" % line.product.price}
                for line in cart.lines
            ],
            "total": "%.2f" % total(cart),
        }
    )
