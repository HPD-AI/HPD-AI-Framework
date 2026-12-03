# HPD-AI — Website

An Apple-inspired, static website for the HPD-AI Framework ecosystem.

## Included

- `index.html` — approved story-first homepage, preserving the original visual direction and HPD “H” composition.
- `frameworks.html` — searchable directory covering all 12 framework families.
- `frameworks/*.html` — 12 dedicated framework pages with specific architecture illustrations, capabilities, and related frameworks.
- `docs.html` — resource hub, linking to published documentation where verified and otherwise to the canonical framework catalog.
- `assets/marks/` — 12 original exploratory HPD framework icons; these are not claimed to be official product marks.
- `assets/site.css`, `assets/product.css`, `assets/site.js` — site styles and small, dependency-free interaction script.
- `frameworks.json` — structured editorial content for future changes.
- `favicon.svg`, `robots.txt` — simple site assets.

## Preview

Serve the folder with **any** static server. No compilation or package installation is needed.

```bash
python3 -m http.server 8080
```

Then open `http://localhost:8080/`.

For deployment, publish the **contents of this folder** to a static hosting root, e.g. GitHub Pages, Cloudflare Pages, or Netlify. All internal links and assets are relative, so the site also works in a GitHub Pages project subdirectory.

## Content and link policy

The 12 framework descriptions were reviewed against the HPD-AI Framework central repository on November 22, 2026:

- https://github.com/HPD-AI/HPD-AI-Framework
- https://hpd-ai.github.io/HPD-Agent/ (published HPD-Agent documentation)

Where a product-specific documentation site was not verified, links deliberately lead to the matching section of the official framework catalog, rather than a nonexistent docs page. The website does not include release-readiness labels; product maturity and actual implementation details must be verified separately before a live public launch.

The product diagrams are architectural illustrations, **not screenshots or guaranteed implementation behaviors**. The payment ledger numbers are illustrative.

## Production checklist

1. Choose the actual website domain/URL. Then add canonical URLs, a public `og:image`, and a sitemap using that domain.
2. Final editorial approval of framework claims, status, and product logos.
3. Replace catalog links with canonical product documentation links as those become available.
4. Publish the static files to the chosen host and test all deep links on the real deployed URL.
5. Optionally run analytics, privacy/legal checks, and further real-device QA.

## QA

The source passed internal link checks, copy lint (no FAILs), interactive search/menu smoke tests, and an offline browser layout pass at widths 1440, 1024, 768, 390, and 320. Local HTTP navigation was blocked in the preview environment, so the browser tests inlined local assets; **this is not a deployed-site or real-device verification**.

## Self-contained HTML previews (v2 fix)

Every HTML page in this revised build **includes its own CSS, JS and SVG framework marks**.
This avoids the missing-styles problem in file-preview environments that load an HTML page
without exposing its sibling asset files. The `assets/` directory is retained for future
editing and deploying a conventional split-asset website.

The preview copies in `/mnt/data` are for individual-page inspection. To navigate
between pages, extract the entire ZIP, maintaining the directory structure, and open
`index.html` or serve the folder with `python3 -m http.server 8080`.
