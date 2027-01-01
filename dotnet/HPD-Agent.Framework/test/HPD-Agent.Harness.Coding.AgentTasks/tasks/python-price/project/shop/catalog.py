from dataclasses import dataclass

from shop.money import Money


@dataclass(frozen=True)
class Product:
    sku: str
    name: str
    price: Money
    category: str


PRODUCTS = {
    p.sku: p
    for p in [
        Product("tea", "Green tea", Money.of("4.35"), "food"),
        Product("cup", "Cup", Money.of("7.10"), "kitchen"),
        Product("pot", "Teapot", Money.of("29.99"), "kitchen"),
        Product("book", "The Book of Tea", Money.of("12.45"), "books"),
    ]
}


def cheapest(category: str) -> Product:
    return min((p for p in PRODUCTS.values() if p.category == category), key=lambda p: p.price)
