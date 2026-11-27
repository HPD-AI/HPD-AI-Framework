import { matchStudioRoute, type StudioRouteMatch, type StudioVisiblePage } from '@hpd-research/hpd-studio-core';

export interface StudioHistoryRoute {
  readonly page: StudioVisiblePage;
  readonly match: StudioRouteMatch;
}

/** Typed browser-history router backed exclusively by principal-disclosed route definitions. */
export class StudioHistoryRouter {
  readonly #pages: readonly StudioVisiblePage[];
  readonly #listeners = new Set<(route: StudioHistoryRoute | null) => void>();
  readonly #pop = () => this.#publish(this.match(this.#currentUrl()));
  readonly #click = (event: MouseEvent) => this.#followLink(event);
  #current: StudioHistoryRoute | null;
  #disposed = false;
  constructor(pages: readonly StudioVisiblePage[]) {
    this.#pages = Object.freeze([...pages]); this.#current = this.match(this.#currentUrl());
    globalThis.addEventListener('popstate', this.#pop);
    globalThis.addEventListener('click', this.#click);
  }
  get current(): StudioHistoryRoute | null { return this.#current; }
  match(url: string): StudioHistoryRoute | null {
    for (const page of this.#pages) {
      const match = matchStudioRoute(page.route, url);
      if (match) return Object.freeze({ page, match });
    }
    return null;
  }
  navigate(url: string, replace = false): StudioHistoryRoute | null {
    if (this.#disposed) return null;
    const route = this.match(url); if (!route) return null;
    const target = new URL(url.slice(1), document.baseURI);
    if (replace) globalThis.history.replaceState(null, '', target); else globalThis.history.pushState(null, '', target);
    this.#publish(route); return route;
  }
  subscribe(listener: (route: StudioHistoryRoute | null) => void): () => void {
    this.#listeners.add(listener); try { listener(this.#current); } catch { /* initial observers are isolated */ }
    return () => this.#listeners.delete(listener);
  }
  dispose(): void {
    if (this.#disposed) return; this.#disposed = true; this.#listeners.clear(); globalThis.removeEventListener('popstate', this.#pop);
    globalThis.removeEventListener('click', this.#click);
  }
  #currentUrl(): string {
    return this.#studioPath(globalThis.location.pathname, globalThis.location.search) ?? '/';
  }
  #studioPath(pathname: string, search: string): string | null {
    const base = new URL(document.baseURI);
    if (!pathname.startsWith(base.pathname)) return null;
    return `/${pathname.slice(base.pathname.length)}${search}`;
  }
  /** Routes a plain click on a link to a Studio page in place, so following it does not reload the shell. */
  #followLink(event: MouseEvent): void {
    if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    const anchor = (event.target as Element | null)?.closest?.('a[href]') as HTMLAnchorElement | null | undefined;
    if (!anchor || (anchor.target && anchor.target !== '_self') || anchor.hasAttribute('download')) return;
    const target = new URL(anchor.href, document.baseURI);
    if (target.origin !== new URL(document.baseURI).origin || target.hash) return;
    const path = this.#studioPath(target.pathname, target.search);
    if (path === null || !this.match(path)) return;
    event.preventDefault();
    this.navigate(path);
  }
  #publish(route: StudioHistoryRoute | null): void {
    this.#current = route; for (const listener of this.#listeners) try { listener(route); } catch { /* route observers are isolated */ }
  }
}
