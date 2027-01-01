import type { Stock } from "./stock.js";

export function low(stock: Stock, below: number): string[] {
  return stock.items().filter((item) => stock.count(item) < below);
}

export function total(stock: Stock): number {
  return stock.items().reduce((sum, item) => sum + stock.count(item), 0);
}

export function report(stock: Stock): string {
  return `${stock.items().length} items, ${total(stock)} pieces, low: ${low(stock, 3).join(", ") || "none"}`;
}
