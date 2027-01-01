/** Keeps values by key. It answers later, because the values are going to live in a database. */
export class Store<T> {
  private readonly values = new Map<string, T>();

  async get(key: string): Promise<T | undefined> {
    await new Promise((done) => setTimeout(done, 1));
    return this.values.get(key);
  }

  async set(key: string, value: T): Promise<void> {
    await new Promise((done) => setTimeout(done, 1));
    this.values.set(key, value);
  }

  async keys(): Promise<string[]> {
    return [...this.values.keys()].sort();
  }
}
