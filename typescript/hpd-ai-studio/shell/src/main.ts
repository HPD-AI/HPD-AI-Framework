import { initializeAppearance } from './studio/appearance.ts';
import { mount } from 'svelte';
import App from './App.svelte';
import { readStudioHostContract } from './studio/host-contract.ts';
import { StudioShellRuntime } from './studio/shell-runtime.ts';
// Math in replies: the headless markdown ships no CSS, so the shell loads KaTeX's, with its fonts served from here.
import 'katex/dist/katex.min.css';
import './styles.css';

const target = document.getElementById('app');
if (!target) throw new Error('base.studio.mountTargetMissing');

initializeAppearance();

const host = await readStudioHostContract();
const runtime = new StudioShellRuntime(host);
const isFreshAuthenticationCallback = runtime.authentication.consumeFreshAuthenticationCallback();
const mounted = isFreshAuthenticationCallback ? null : mount(App, { target, props: { runtime } });
if (isFreshAuthenticationCallback) {
  target.textContent = 'Authentication complete. This window can be closed.';
  globalThis.close();
} else await runtime.start();

export default mounted;
