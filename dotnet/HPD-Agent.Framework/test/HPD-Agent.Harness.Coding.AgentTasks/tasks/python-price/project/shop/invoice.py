from shop.cart import Cart
from shop.discounts import book_discount, bulk_discount, shipping


def total(cart: Cart) -> float:
    return round(cart.subtotal() - book_discount(cart) - bulk_discount(cart) + shipping(cart), 2)


def render(cart: Cart) -> str:
    rows = [f"{line.count} x {line.product.name}: {line.total():.2f}" for line in cart.lines]
    discount = book_discount(cart) + bulk_discount(cart)
    if discount > 0:
        rows.append(f"Discount: -{discount:.2f}")
    if shipping(cart) > 0:
        rows.append(f"Shipping: {shipping(cart):.2f}")
    rows.append(f"Total: {total(cart):.2f}")
    return "\n".join(rows)
