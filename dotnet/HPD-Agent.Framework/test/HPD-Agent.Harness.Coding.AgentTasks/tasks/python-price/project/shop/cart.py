from dataclasses import dataclass, field

from shop.catalog import PRODUCTS, Product


@dataclass
class Line:
    product: Product
    count: int

    def total(self) -> float:
        return round(self.product.price * self.count, 2)


@dataclass
class Cart:
    lines: list[Line] = field(default_factory=list)

    def add(self, sku: str, count: int = 1) -> None:
        for line in self.lines:
            if line.product.sku == sku:
                line.count += count
                return
        self.lines.append(Line(PRODUCTS[sku], count))

    def subtotal(self) -> float:
        return round(sum(line.total() for line in self.lines), 2)
