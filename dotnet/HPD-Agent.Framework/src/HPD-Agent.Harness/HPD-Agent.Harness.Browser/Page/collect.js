// What is needed to follow a list while it is scrolled or paged: where it stands, so that it is found again in another document, and what scrolls it. A function of the reader's kit.
(kit) => {
  const { words, tag, attr, prop, styleOf, up, kids, kind, inside, boxOf, clip, roleOf, nameOf, refOf, byRef } = kit;
  const text = Object.getOwnPropertyDescriptor(Node.prototype, 'textContent').get, raw = e => text.call(e) || '';
  const elementsOf = e => [...kids(e)].filter(k => kind(k) === 1), visible = e => Element.prototype.checkVisibility.call(e, { visibilityProperty: true });
  const brief = e => { const role = roleOf(e), name = nameOf(e, role); return { ref: refOf(e), role: role || undefined, name: words(name).slice(0, 100) || undefined, text: role && name ? undefined : words(raw(e)).slice(0, 100) || undefined }; };

  // ------------------------------------------------------------------ the same place in another document

  /** Where an element stands, in words that hold in another document of the same site too. */
  function place(e) {
    const path = [];
    for (let x = e; x && x !== document.documentElement; x = up(x)) { const all = up(x) ? elementsOf(up(x)).filter(k => tag(k) === tag(x)) : [x]; path.unshift([tag(x), attr(x, 'class') || '', all.indexOf(x)]); }
    const role = roleOf(e);
    return { tag: tag(e), id: attr(e, 'id') || undefined, role, name: nameOf(e, role) || undefined, path };
  }

  /** What stands in this place now: what has its id, or its role and name when nothing else has them, or else what the same way leads to. */
  function again({ tag: t, id, role, name, path }) {
    const named = id && document.getElementById(id);
    if (named && tag(named) === t) return named;
    if (name) { const all = [...document.getElementsByTagName(t)].filter(e => roleOf(e) === role && nameOf(e, role) === name && visible(e)); if (all.length === 1) return all[0]; }
    let at = document.documentElement;
    for (const [kindOf, classes, n] of path) {
      const all = elementsOf(at).filter(k => tag(k) === kindOf), alike = all.filter(k => (attr(k, 'class') || '') === classes);
      // A notice that comes before it moves it on by one.
      at = all[n] && (attr(all[n], 'class') || '') === classes ? all[n] : alike.length === 1 ? alike[0] : all[n];
      if (!at) return null;
    }
    return at;
  }

  // ------------------------------------------------------------------ what scrolls it

  const frame = () => Promise.all([Promise.race([new Promise(done => requestAnimationFrame(() => done())), new Promise(done => setTimeout(done, 60))]), new Promise(done => setTimeout(done, 12))]);
  const whole = () => document.scrollingElement || document.documentElement;
  const rolls = e => /auto|scroll|overlay/.test(styleOf(e).overflowY) && prop(e, 'scrollHeight') > prop(e, 'clientHeight') + 4 && prop(e, 'clientHeight') > 40;
  /** The innermost thing around it that scrolls: a box, or the page. */
  function scrollerOf(e) {
    for (let p = e; p && p !== whole() && p !== document.documentElement; p = up(p))
      if (rolls(p) && (p !== document.body || styleOf(document.documentElement).overflowY !== 'visible')) return p;       // what the body says is the page's, unless the page says something itself
    return whole();
  }

  /**
   * Where the list stands in what scrolls it, once that stands still, with a point where the wheel turns that and nothing else. last: the refs of its first and last rows.
   * top: how far it is scrolled, rest: how far it still can be, high: how much is seen at once; row: where the last row begins, from the top of what is seen; above: it is all further up;
   * passed: the end of the list is in sight, and no room is kept below for rows that are not drawn yet; behind: the tab is not in front, where some browsers scroll nothing.
   */
  async function reach({ from, on, last }) {
    kit.begin(from);
    const answer = x => ({ ...x, next: kit.next() }), list = byRef(on), rows = last.map(byRef).filter(Boolean);
    if (!list) return answer({ no: 'gone' });
    const by = scrollerOf(rows.length ? up(rows[0]) : list), isPage = by === whole(), top = () => prop(by, 'scrollTop');
    for (let was = NaN, still = 0, end = performance.now() + 3000; still < 3 && performance.now() < end; await frame()) { still = Math.abs(top() - was) < 1 ? still + 1 : 0; was = top(); }

    const screen = kit.screenOf(), seen = () => isPage ? screen : clip(boxOf(by), screen), full = isPage ? screen.y1 : prop(by, 'clientHeight');
    let v = seen();
    if (v.y1 - v.y0 < Math.min(full, screen.y1) * 0.6) { Element.prototype.scrollIntoView.call(by, { block: 'center', inline: 'nearest', behavior: 'instant' }); await frame(); v = seen(); }
    const high = v.y1 - v.y0, rest = Math.max(0, prop(by, 'scrollHeight') - prop(by, 'clientHeight') - top());
    const boxes = rows.map(boxOf), ends = Math.max(-Infinity, ...boxes.map(b => b.y1)), begins = Math.max(-Infinity, ...boxes.map(b => b.y0)), tall = Math.max(20, ends - begins);

    // Lists that draw only what is in sight keep room for the others.
    let room = false;
    for (let p = rows.length ? up(rows[0]) : list, n = 0; p && n < 6 && p !== document.documentElement; p = up(p), n++) {
      const bottom = p === by ? boxOf(p).y0 - top() + prop(p, 'scrollHeight') : boxOf(p).y1;
      if (bottom - ends > Math.max(100, 2 * tall)) { room = !elementsOf(p).some(k => !rows.some(r => inside(k, r)) && boxOf(k).y0 >= ends - 2 && /\S/.test(raw(k))); break; }
      if (p === by) break;
    }

    const at = (x, y) => { let t = document.elementFromPoint(x, y); while (t && kit.shadow(t)) { const i = kit.shadow(t).elementFromPoint(x, y); if (!i || i === t) break; t = i; } return t; };
    const own = clip(boxOf(list), v), areas = own.y1 - own.y0 > 10 && own.x1 - own.x0 > 10 ? [own, v] : [v];
    let point = null, over = null;
    for (const a of areas) for (const [s, t] of [[0.5, 0.5], [0.5, 0.25], [0.5, 0.75], [0.25, 0.5], [0.75, 0.5], [0.1, 0.1], [0.9, 0.9], [0.1, 0.9], [0.9, 0.1]]) {
      if (point) break;
      const x = Math.min(a.x0 + (a.x1 - a.x0) * s, screen.x1 - 1), y = Math.min(a.y0 + (a.y1 - a.y0) * t, screen.y1 - 1), hit = at(x, y);
      if (hit && !/^i?frame$/.test(tag(hit)) && scrollerOf(hit) === by) point = { x, y }; else if (hit) over ||= hit;
    }
    if (!point) return answer({ no: 'covered', things: over ? [brief(over)] : undefined });
    return answer({ ...point, top: top(), rest, high, row: rows.length ? begins - v.y0 : 0, above: rows.length > 0 && ends < v.y0, passed: !rows.length || ends <= v.y1 + 1 && !room, behind: document.visibilityState === 'hidden' });
  }

  /** Goes back to where the list was, without the wheel: that may be what went too far. */
  function rewind({ from, on, last, top }) {
    kit.begin(from);
    const list = byRef(on), rows = last.map(byRef).filter(Boolean);
    if (list) Element.prototype.scrollTo.call(scrollerOf(rows.length ? up(rows[0]) : list), { top, behavior: 'instant' });
    return { next: kit.next() };
  }

  return { place, again, reach, rewind };
}
