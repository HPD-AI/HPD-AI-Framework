import { mount, unmount } from "svelte";
import type { StudioPageComponent, StudioPageMountHandle, StudioPageProps } from "@hpd-research/hpd-studio-core";

/**
 * Mounts a page once and keeps it. Prop updates reach the live instance, so the page keeps its local
 * state (open panels, drafts, scroll) when the shell sends new props.
 */
export function mountStudioPage(component: StudioPageComponent, target: HTMLElement,
  initial: StudioPageProps): StudioPageMountHandle {
  // Raw: the shell's props are frozen host objects; replacing the whole value is the only change.
  let current = $state.raw(initial);
  const props = {} as StudioPageProps;
  for (const key of Object.keys(initial) as (keyof StudioPageProps)[]) {
    Object.defineProperty(props, key, { enumerable: true, get: () => current[key] });
  }
  let instance: ReturnType<typeof mount> | null = mount(component, { target, props });
  return Object.freeze({
    update(next: StudioPageProps): void {
      if (instance) current = next;
    },
    destroy(): void {
      if (!instance) return;
      const mounted = instance;
      instance = null;
      void unmount(mounted);
    }
  });
}
