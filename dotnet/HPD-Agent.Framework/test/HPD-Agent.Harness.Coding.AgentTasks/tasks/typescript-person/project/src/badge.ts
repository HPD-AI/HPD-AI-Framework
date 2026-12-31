import type { Person } from "./person.js";

/** "Ada Lovelace" is AL, "Plato" is P. */
export function initials(person: Person): string {
  return person.name.split(" ").map((part) => part[0]!.toUpperCase()).join("");
}

export function badge(person: Person): string {
  return `[${initials(person)}] ${person.name}`;
}
