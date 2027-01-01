from shop.cart import Cart

FREE_SHIPPING_FROM = 50.0
SHIPPING = 4.95


def book_discount(cart: Cart) -> float:
    """Ten percent off every book."""
    books = sum(line.total() for line in cart.lines if line.product.category == "books")
    return round(books * 0.10, 2)


def bulk_discount(cart: Cart) -> float:
    """Five percent off a line of ten or more."""
    return round(sum(line.total() * 0.05 for line in cart.lines if line.count >= 10), 2)


def shipping(cart: Cart) -> float:
    after = cart.subtotal() - book_discount(cart) - bulk_discount(cart)
    return 0.0 if after >= FREE_SHIPPING_FROM or not cart.lines else SHIPPING
