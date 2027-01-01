import { Store } from "./store.js";

export class Stock {
  constructor(private readonly store: Store<number> = new Store<number>()) {}

  count(item: string): number {
    return this.store.get(item) ?? 0;
  }

  has(item: string): boolean {
    return this.store.get(item) !== undefined;
  }

  receive(item: string, count: number): void {
    this.store.set(item, this.count(item) + count);
  }

  /** Takes items out, or throws and takes nothing. */
  take(item: string, count: number): void {
    const left = this.count(item) - count;
    if (left < 0) throw new Error(`only ${this.count(item)} of ${item} left`);
    this.store.set(item, left);
  }

  items(): string[] {
    return this.store.keys();
  }
}
