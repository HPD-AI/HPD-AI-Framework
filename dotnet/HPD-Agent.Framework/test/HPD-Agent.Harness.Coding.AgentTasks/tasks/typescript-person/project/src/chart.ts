import type { Directory } from "./directory.js";

/** Who reports to whom, up to the top: "Ada Lovelace < Charles Babbage". */
export function chain(directory: Directory, id: number): string {
  const names: string[] = [];
  for (let person = directory.get(id); person; person = person.managerId === undefined ? undefined : directory.get(person.managerId)) names.push(person.name);
  return names.join(" < ");
}
