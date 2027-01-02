// What a picture needs to know of a page: where a thing is in it, what there is at each place, and whether that is still so when somebody points into the picture later.
// A function of the reader's kit.
(kit) => {
  const { words, up, kids, inside, boxOf, clip, styleOf, screenOf, hidden, roleOf, nameOf, statesOf, refOf, byRef, closest, clickable, is, CONTROL } = kit;
  const text = Object.getOwnPropertyDescriptor(Node.prototype, 'textContent').get, raw = e => text.call(e) || '';
  const wait = ms => new Promise(done => setTimeout(done, ms));
  const frame = () => Promise.all([Promise.race([new Promise(done => requestAnimationFrame(() => done())), wait(60)]), wait(12)]);
  const at = (x, y) => { let t = document.elementFromPoint(x, y); while (t && kit.shadow(t)) { const i = kit.shadow(t).elementFromPoint(x, y); if (!i || i === t) break; t = i; } return t; };
  const OTHERS = 'a[href], button, input:not([type=hidden]), select, textarea, summary, [role=button], [role=link], [role=checkbox], [role=switch], [role=tab], [role=menuitem], [role=option]';
  const inPage = b => ({ x0: b.x0 + scrollX, y0: b.y0 + scrollY, x1: b.x1 + scrollX, y1: b.y1 + scrollY });
  const fixed = e => { for (let p = e; p; p = up(p)) if (/^(fixed|sticky)$/.test(styleOf(p).position)) return true; return false; };

  const screen = ({ from }) => { kit.begin(from); const d = document.scrollingElement || document.documentElement; return { x: scrollX, y: scrollY, width: innerWidth, height: innerHeight, all: Math.max(d.scrollHeight, innerHeight), wide: Math.max(d.scrollWidth, innerWidth), next: kit.next() }; };

  /** Where a thing is in its document, without what the boxes around it cut off. Nothing is scrolled for it. */
  function region({ from, on }) {
    kit.begin(from);
    const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    let b = boxOf(e);
    for (let p = up(e); p && p !== document.body && p !== document.documentElement; p = up(p)) { const s = styleOf(p); if (s.overflowX !== 'visible' || s.overflowY !== 'visible') b = clip(b, boxOf(p)); if (s.position === 'fixed') break; }
    b = inPage(b);
    if (hidden(e) || b.x1 - b.x0 < 1 || b.y1 - b.y0 < 1) return { no: 'hidden', next: kit.next() };
    return { x: b.x0, y: b.y0, width: b.x1 - b.x0, height: b.y1 - b.y0, sight: !clip(boxOf(e), screenOf()).empty, what: { ref: refOf(e), role: roleOf(e) || undefined, name: words(nameOf(e, roleOf(e))) || undefined }, next: kit.next() };
  }
  /** The same for what is in a frame: a place in its document as one in this. */
  function around({ from, on, x, y, width, height, left, top }) {
    kit.begin(from);
    const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const r = boxOf(e), s = styleOf(e), x0 = r.x0 + e.clientLeft + parseFloat(s.paddingLeft), y0 = r.y0 + e.clientTop + parseFloat(s.paddingTop);
    const b = clip({ x0: x0 + x - left, y0: y0 + y - top, x1: x0 + x - left + width, y1: y0 + y - top + height }, r);
    return b.x1 - b.x0 < 1 || b.y1 - b.y0 < 1 ? { no: 'hidden', next: kit.next() } : { x: b.x0 + scrollX, y: b.y0 + scrollY, width: b.x1 - b.x0, height: b.y1 - b.y0, next: kit.next() };
  }

  /** Waits until two looks show the same places, and no movement runs that ends by itself. */
  async function calm({ from, most }) {
    kit.begin(from);
    const look = () => [...document.querySelectorAll('body *')].slice(0, 1500).map(e => { const b = e.getBoundingClientRect(); return `${b.x | 0},${b.y | 0},${b.width | 0}`; }).join();
    const runs = () => document.getAnimations().some(a => a.playState === 'running' && a.effect?.getTiming().iterations !== Infinity);
    for (let was = look(), end = performance.now() + most; ; ) { await wait(60); await frame(); const now = look(); if (now === was && !runs()) return { calm: true, next: kit.next() }; if (performance.now() > end) return { calm: false, next: kit.next() }; was = now; }
  }

  // ------------------------------------------------------------------ what was there

  const pictures = new Map(), MOST = 4000;
  const says = e => { const t = raw(e); return t.length < 300 ? words(t) : ''; };
  /** Keeps what stands where in a picture, in places of the page; of what stays on the screen when the page scrolls, in places of the screen. */
  function remember({ from, capture, x, y, width, height }) {
    kit.begin(from);
    const all = new Map(), part = { x0: x, y0: y, x1: x + width, y1: y + height };
    for (const e of document.querySelectorAll('body, body *')) {
      if (all.size >= MOST) break;
      const b = boxOf(e); if (b.x1 - b.x0 < 1 || b.y1 - b.y0 < 1 || clip(inPage(b), part).empty) continue;
      const stays = fixed(e); all.set(e, { b: stays ? b : inPage(b), stays, says: says(e) });
    }
    pictures.set(capture, { all, sx: scrollX, sy: scrollY });
    if (pictures.size > 30) pictures.delete(pictures.keys().next().value);
    return { next: kit.next() };
  }
  const near = (a, b) => Math.abs(a.x0 - b.x0) <= 3 && Math.abs(a.y0 - b.y0) <= 3 && sized(a, b);
  const sized = (a, b) => Math.abs((a.x1 - a.x0) - (b.x1 - b.x0)) <= 3 && Math.abs((a.y1 - a.y0) - (b.y1 - b.y0)) <= 3;
  /** What a point of a picture is now: where it is on the screen and what is there, or that it is something else than what the picture shows. x and y are places of the page as it was. */
  async function pointed({ from, capture, x, y }) {
    kit.begin(from);
    const was = pictures.get(capture), no = more => ({ no: 'other', ...more, next: kit.next() }); if (!was) return no();
    const now = e => was.all.get(e).stays ? boxOf(e) : inPage(boxOf(e)), same = e => was.all.has(e) && e.isConnected && was.all.get(e).says === says(e);
    const holds = (b, x, y) => x >= b.x0 && x < b.x1 && y >= b.y0 && y < b.y1;
    // The smallest thing that was at the point says how it moved since, whichever box it scrolls in.
    let it = null, size = Infinity;
    for (const [e, k] of was.all) {
      const px = k.stays ? x - was.sx : x, py = k.stays ? y - was.sy : y, area = (k.b.x1 - k.b.x0) * (k.b.y1 - k.b.y0);
      if (area < size && e.isConnected && holds(k.b, px, py)) { it = e; size = area; }
    }
    const tries = [];
    if (it && same(it) && sized(now(it), was.all.get(it).b)) tries.push(() => { const k = was.all.get(it), b = boxOf(it), px = k.stays ? x - was.sx : x, py = k.stays ? y - was.sy : y; return { x: b.x0 + px - k.b.x0, y: b.y0 + py - k.b.y0 }; });
    // It can have been under something that lay over it in the picture.
    tries.push(() => ({ x: x - was.sx, y: y - was.sy }), () => ({ x: x - scrollX, y: y - scrollY }));
    for (const place of tries) {
      let p = place();
      if (p.x < 0 || p.y < 0 || p.x >= innerWidth || p.y >= innerHeight) {
        if (place === tries[1] && tries.length === 3) continue;
        scrollTo({ left: Math.max(0, scrollX + p.x - innerWidth / 2), top: Math.max(0, scrollY + p.y - innerHeight / 2), behavior: 'instant' }); await frame(); p = place();
      }
      const hit = at(p.x, p.y);
      if (!hit || !same(hit) || !(near(now(hit), was.all.get(hit).b) || hit === it || inside(it, hit) && sized(now(hit), was.all.get(hit).b))) continue;
      const c = closest(hit, OTHERS) || hit, r = roleOf(c);
      return { x: p.x, y: p.y, hit: refOf(hit), what: { ref: refOf(c), role: r || undefined, name: words(nameOf(c, r)) || undefined, states: statesOf(c) }, next: kit.next() };
    }
    return no();
  }

  /** What can be used in a part of the page that is on the screen, each with the middle of what can be pressed of it. */
  function labels({ from, x, y, width, height }) {
    kit.begin(from);
    const out = [], part = { x0: x, y0: y, x1: x + width, y1: y + height }, seen = clip({ x0: part.x0 - scrollX, y0: part.y0 - scrollY, x1: part.x1 - scrollX, y1: part.y1 - scrollY }, screenOf());
    for (const e of document.querySelectorAll('body *')) {
      if (out.length >= 100) break;
      if (!is(e, CONTROL) && !is(e, OTHERS) && !clickable(e, styleOf(e), '')) continue;
      const b = clip(boxOf(e), seen); if (b.empty || b.x1 - b.x0 < 3 || b.y1 - b.y0 < 3 || hidden(e)) continue;
      const px = (b.x0 + b.x1) / 2, py = (b.y0 + b.y1) / 2, hit = at(px, py); if (!hit || !inside(e, hit)) continue;
      const r = roleOf(e); out.push({ ref: refOf(e), role: r || undefined, name: words(nameOf(e, r)) || undefined, x: px + scrollX, y: py + scrollY });
    }
    return { labels: out, next: kit.next() };
  }

  return { screen, region, around, calm, remember, pointed, labels };
}
