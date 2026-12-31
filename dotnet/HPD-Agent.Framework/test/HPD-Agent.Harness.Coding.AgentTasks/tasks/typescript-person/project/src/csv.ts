import type { Directory } from "./directory.js";
import { address } from "./mail.js";

/** One line for each person: id, full name, address. */
export function csv(directory: Directory): string {
  return directory.sorted().map((person) => [person.id, person.name, address(person)].join(",")).join("\n");
}
