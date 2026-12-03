# Deployment notes

The website is a static directory: no Node packages, server-side API, or build pipeline required.

## GitHub Pages

1. In repository Settings → Pages, set the source to **GitHub Actions**.
2. The `Deploy Website` workflow publishes the `website/` folder whenever changes are pushed to `main`. It can also be started manually from the Actions tab.
3. Open the published URL shown in the workflow's deployment summary.
4. Verify the homepage, `frameworks.html`, `docs.html`, and deep links such as `frameworks/rag.html`.

## Cloudflare Pages / Netlify

Use a static site project, no build command, and set the publish directory to the folder holding `index.html`.

## Domain-specific finishing

Once a domain is selected, add SEO canonical URLs and a sitemap, check share-image URLs, and verify that redirects, robots policy, and cache headers fit the deployment.
