import type { Stock } from "./stock.js";

/** Receives a delivery written as "tea=5;cup=2". */
export function unpack(stock: Stock, delivery: string): string[] {
  const fresh: string[] = [];
  for (const part of delivery.split(";")) {
    const [item, count] = part.split("=") as [string, string];
    if (!stock.has(item)) fresh.push(item);
    stock.receive(item, Number(count));
  }
  return fresh;
}
