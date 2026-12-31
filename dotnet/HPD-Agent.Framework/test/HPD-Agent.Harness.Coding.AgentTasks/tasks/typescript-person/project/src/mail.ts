import type { Person } from "./person.js";

/** The address of someone who has none yet: ada.lovelace@example.com, plato@example.com. */
export function address(person: Person): string {
  return person.email ?? person.name.toLowerCase().replace(" ", ".") + "@example.com";
}

export function greeting(person: Person): string {
  return `Dear ${person.name.split(" ")[0]},`;
}
