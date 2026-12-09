import { svelte } from '@sveltejs/vite-plugin-svelte';
import tailwindcss from '@tailwindcss/vite';
import { defineConfig, type Plugin } from 'vitest/config';

/**
 * KaTeX's stylesheet lists each font as woff2, woff and ttf. Every browser Studio supports takes woff2, so the others
 * are dropped before bundling: the shell ships, and the server serves, only the woff2 files.
 */
function katexWoff2Only(): Plugin {
  return {
    name: 'hpd-katex-woff2-only',
    enforce: 'pre',
    transform(code, id) {
      if (!/katex(\.min)?\.css$/.test(id.split('?')[0]!)) return null;
      return code.replace(/,\s*url\([^)]+\.(?:woff|ttf)\)\s*format\("(?:woff|truetype)"\)/g, '');
    }
  };
}

export default defineConfig({
  plugins: [katexWoff2Only(), svelte(), tailwindcss()],
  base: './',
  test: { exclude: ['test-e2e/**', 'node_modules/**'] },
  build: {
    outDir: 'prebuilt',
    emptyOutDir: true,
    manifest: true,
    // Fonts are never inlined: the policy allows font-src 'self' only, so a data: font would be blocked.
    assetsInlineLimit: file => (file.endsWith('.woff2') ? false : undefined),
    rollupOptions: {
      output: {
        entryFileNames: 'assets/hpd-studio-shell.js',
        chunkFileNames: 'assets/chunk-[hash].js',
        assetFileNames: asset => asset.names.some(name => name.endsWith('.css')) ? 'assets/hpd-studio-shell.css'
          // Fixed names, so the server can embed and serve exactly these; the shell CSS's ?v= digest busts caches.
          : asset.names.some(name => name.endsWith('.woff2')) ? 'assets/fonts/[name][extname]'
          : 'assets/[name]-[hash][extname]'
      }
    }
  }
});
