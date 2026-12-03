# Deployment notes

The website is a static directory: no Node packages, server-side API, or build pipeline required.

## GitHub Pages

1. Add the files to the publishing branch under the repository root, or place them in `docs/` and select that folder in the repository's Pages settings.
2. Enable **Deploy from a branch** in Settings → Pages and choose the branch/folder.
3. Wait for GitHub Pages to publish and open the generated URL.
4. Verify the homepage, `frameworks.html`, `docs.html`, and deep links such as `frameworks/rag.html`.

## Cloudflare Pages / Netlify

Use a static site project, no build command, and set the publish directory to the folder holding `index.html`.

## Domain-specific finishing

Once a domain is selected, add SEO canonical URLs and a sitemap, check share-image URLs, and verify that redirects, robots policy, and cache headers fit the deployment.
