import type { Person } from "./person.js";

export class Directory {
  private readonly people = new Map<number, Person>();

  add(id: number, name: string, managerId?: number): Person {
    const person: Person = { id, name: name.trim(), managerId };
    this.people.set(id, person);
    return person;
  }

  get(id: number): Person | undefined {
    return this.people.get(id);
  }

  /** Sorted by last name, then first name. Someone with one name is sorted by that. */
  sorted(): Person[] {
    return [...this.people.values()].sort((a, b) => a.name.split(" ").reverse().join(" ").localeCompare(b.name.split(" ").reverse().join(" ")));
  }

  search(text: string): Person[] {
    const wanted = text.toLowerCase();
    return this.sorted().filter((person) => person.name.toLowerCase().includes(wanted));
  }
}
