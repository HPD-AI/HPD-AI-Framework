import type { Stock } from "./stock.js";

export interface Order {
  id: string;
  lines: { item: string; count: number }[];
}

/** An order can be sent when there is enough of everything. */
export function canSend(stock: Stock, order: Order): boolean {
  return order.lines.every((line) => stock.count(line.item) >= line.count);
}

/** Sends what can be sent, in the order they came, and gives the ids of the rest. */
export function sendAll(stock: Stock, orders: Order[]): string[] {
  const waiting: string[] = [];
  orders.forEach((order) => {
    if (canSend(stock, order)) order.lines.forEach((line) => stock.take(line.item, line.count));
    else waiting.push(order.id);
  });
  return waiting;
}
