export interface PersonName {
  first: string;
  /** Some people have only one name. */
  last?: string;
}

export interface Person {
  id: number;
  name: PersonName;
  email?: string;
  managerId?: number;
}
