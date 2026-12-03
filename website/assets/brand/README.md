# HPD-AI brand mark

The HPD-AI logo is the **stepped H**: two pillars with offset segments, joined by a
small connector block. The left pillar starts lower than the right one, which gives
the mark its "step".

The shape never changes. Color carries meaning:

- **Pillars** are always ink. They are the HPD-AI parent brand.
- **Connector** is the accent. Blue for the master mark, the product color for
  each framework.

> Status: live on the HPD-AI site (nav, footer, favicon, `brand.html`) and in the
> HPD-Agent docs (logo, dark-mode logo, favicons).

## Geometry

`viewBox="0 0 28 28"`, every corner `rx="2.5"` except the connector (`rx="2.2"`).

| Part              | x  | y    | w | h  |
| ----------------- | -- | ---- | - | -- |
| Left pillar, top  | 1  | 6    | 8 | 10 |
| Left pillar, low  | 1  | 18   | 8 | 9  |
| Right pillar, top | 19 | 1    | 8 | 12 |
| Right pillar, low | 19 | 15   | 8 | 12 |
| Connector         | 10 | 12.5 | 8 | 7  |

Keep clear space of at least one pillar width (8 units) around the mark. Don't go
below 16px; at 16px use the favicon file, which sits on a tile.

## Master mark

| File                    | Pillars   | Connector | Use                                   |
| ----------------------- | --------- | --------- | ------------------------------------- |
| `hpd-ai.svg`            | `#1D1D1F` | `#1766D7` | Default, on light backgrounds         |
| `hpd-ai-dark.svg`       | `#F5F5F7` | `#5C9BFF` | Dark sections and dark mode           |
| `hpd-ai-mono.svg`       | `#1D1D1F` | `#8F939C` | One-color contexts on light           |
| `hpd-ai-mono-white.svg` | `#FFFFFF` | `#9AA0AA` | One-color contexts on dark or photos  |
| `favicon.svg`           | `#1D1D1F` | `#1766D7` | Browser tab, on a `#F8F9FB` tile      |
| `hpd-ai-avatar.png`      | `#1D1D1F` | `#1766D7` | 1024x1024 avatar export with clear space and background |
| `hpd-ai-avatar-square.png` | `#1D1D1F` | `#1766D7` | 1024x1024 PNG with a white, square-cornered background |

## Product accents

Each framework uses the same ink H. Only the connector takes the product color, so
every product reads as part of HPD-AI while staying distinct. Dark variants use the
same color lightened 30% toward white.

| Product        | Accent    | Dark accent | Files                                  | Status   |
| -------------- | --------- | ----------- | -------------------------------------- | -------- |
| Agent          | `#1766D7` | `#5D94E3`   | `products/agent(-dark).svg`            | Approved |
| RAG            | `#11A683` | `#58C1A8`   | `products/rag(-dark).svg`              | Approved |
| Graph          | `#6D5DFC` | `#998EFD`   | `products/graph(-dark).svg`            | Approved |
| ML             | `#F0643C` | `#F49276`   | `products/ml(-dark).svg`               | Approved |
| Auth           | `#D9A400` | `#E4BF4C`   | `products/auth(-dark).svg`             | Approved |
| Payments       | `#E0457B` | `#E97DA3`   | `products/payments(-dark).svg`         | Approved |
| Base           | `#7A8394` | `#A2A8B4`   | `products/base(-dark).svg`             | Proposed |
| Extract        | `#0EA5C6` | `#56C0D7`   | `products/extract(-dark).svg`          | Proposed |
| Gateway        | `#B7791F` | `#CDA162`   | `products/gateway(-dark).svg`          | Proposed |
| Environment    | `#5FA82E` | `#8FC26D`   | `products/environment(-dark).svg`      | Proposed |
| TUI            | `#9333EA` | `#B370F0`   | `products/tui(-dark).svg`              | Proposed |
| Realtime Media | `#E5484D` | `#ED7F82`   | `products/realtimemedia(-dark).svg`    | Proposed |

The accent marks are the product's *brand* mark (nav, social, package icons). The
line-drawn icons in `assets/marks/` stay as the illustrative product icons on pages.

## Don'ts

- Don't recolor the pillars. Ink, or near-white on dark, only.
- Don't use two accent colors in one mark.
- Don't rotate, mirror, stretch or re-space the pieces. Mirroring flips the step.
- Don't put the color mark on a busy photo; use `hpd-ai-mono-white.svg`.

## Rollout checklist

- [ ] Reverse-image check on `hpd-ai.svg` (not yet done for the stepped version)
- [x] hpd-ai-complete: replace the `.brand__mark` SVG on all 15 pages
- [x] hpd-ai-complete: replace `favicon.svg` and its base64 copies in each page
- [x] HPD-Agent docs: `public/logo.svg`, `public/favicon.svg`, `public/favicon.ico`,
      plus the dark-mode logo
- [x] Export `hpd-ai-avatar.png` for GitHub organization avatar uploads
- [x] Remove the obsolete `hpd-ai-logo.jpg` from the site root
