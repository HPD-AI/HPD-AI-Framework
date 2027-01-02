// What dragging and scrolling need to know of a page: where a thing is without pressing it, where words begin and end, and what scrolls. A function of the reader's kit.
(kit) => {
  const { words, letters, up, parent, kids, kind, inside, boxOf, clip, styleOf, screenOf, roleOf, nameOf, refOf, byRef, prop, is } = kit;
  const wait = ms => new Promise(done => setTimeout(done, ms));
  const frame = () => Promise.all([Promise.race([new Promise(done => requestAnimationFrame(() => done())), wait(60)]), wait(12)]);
  const brief = e => ({ ref: refOf(e), role: roleOf(e) || undefined, name: words(nameOf(e, roleOf(e))) || undefined });

  /** What is left of it on the screen, when the boxes around it that scroll or cut are taken into account. */
  function seen(e, box = boxOf(e)) {
    let b = box;
    for (let p = up(e); p; p = up(p)) {
      const s = styleOf(p);
      if (p !== document.body && p !== document.documentElement && (s.overflowX !== 'visible' || s.overflowY !== 'visible')) b = clip(b, boxOf(p));
      if (s.position === 'fixed') break;
    }
    return clip(b, screenOf());
  }
  const middle = b => ({ x: (b.x0 + b.x1) / 2, y: (b.y0 + b.y1) / 2 });
  const into = e => Element.prototype.scrollIntoView.call(e, { block: 'center', inline: 'center', behavior: 'instant' });

  async function still(e) {
    for (let n = 0, was = boxOf(e); n < 60; n++) { await frame(); const now = boxOf(e); if (Math.abs(now.x0 - was.x0) + Math.abs(now.y0 - was.y0) < 1) return; was = now; }
  }

  /** The middle of what can be seen of it, brought into sight first. What lies over it does not matter: what is dragged there can itself. */
  async function spot({ from, on }) {
    kit.begin(from);
    const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    let b = seen(e); const all = boxOf(e);
    if (b.empty || (b.x1 - b.x0) * (b.y1 - b.y0) < 0.5 * Math.min((all.x1 - all.x0) * (all.y1 - all.y0), innerWidth * innerHeight)) { into(e); await still(e); b = seen(e); }
    return { ...(b.empty ? { no: 'hidden' } : middle(b)), what: brief(e), next: kit.next() };
  }

  /** The first and the last letter of words in a thing, each as its text and its place in it. */
  function range(e, text) {
    const need = words(text).toLowerCase(), all = []; let joined = '';
    (function walk(n) { for (const k of kids(n)) if (kind(k) === 3) { for (let i = 0; i < k.data.length; i++) { const c = /\s/.test(k.data[i]) ? ' ' : k.data[i].toLowerCase(); if (c === ' ' && (joined === '' || joined.endsWith(' '))) continue; joined += c; while (all.length < joined.length) all.push([k, i]); } } else if (kind(k) === 1) walk(k); })(e);
    const at = joined.indexOf(need); return at < 0 ? null : [all[at], all[at + need.length - 1]];
  }
  /** Where words begin or end, for who chooses them with the pointer. */
  async function edge({ from, on, text, last }) {
    kit.begin(from);
    const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const part = range(e, text); if (!part) return { no: 'gone', next: kit.next() };
    const box = () => { const [n, i] = part[last ? 1 : 0], r = document.createRange(); r.setStart(n, i); r.setEnd(n, i + 1); const c = r.getClientRects(); return c[last ? c.length - 1 : 0]; };
    let r = box(); if (!r) return { no: 'hidden', next: kit.next() };
    if (r.top < 0 || r.bottom > innerHeight) { into(part[0][0].parentElement); await still(e); r = box(); }
    return { x: last ? r.right - 0.5 : r.left + 0.5, y: (r.top + r.bottom) / 2, what: brief(e), next: kit.next() };
  }
  /** Where a thing is in the page, to tell whether it was moved. */
  function lies({ from, on }) { kit.begin(from); const e = byRef(on), b = e && boxOf(e); return { at: e ? [parent(e) ? refOf(parent(e)) : '', [...(parent(e)?.children || [])].indexOf(e), Math.round(b.x0 + scrollX), Math.round(b.y0 + scrollY)].join() : '', next: kit.next() }; }
  /** Chooses them without the pointer, when the browser lost it on the way. */
  function chooseWords({ from, on, text, to, until }) {
    kit.begin(from);
    const a = byRef(on) && range(byRef(on), text), b = byRef(to) && range(byRef(to), until); if (!a || !b) return { no: 'gone', next: kit.next() };
    getSelection().setBaseAndExtent(a[0][0], a[0][1], b[1][0], b[1][1] + 1); return { text: words(String(getSelection())), next: kit.next() };
  }
  function chosen({ from }) { kit.begin(from); return { text: words(String(getSelection())), next: kit.next() }; }

  /** Whether the browser itself would carry it, and not the page: what is declared draggable, and links and pictures that are not declared otherwise. */
  const carried = e => { for (let p = e; p; p = up(p)) { if (prop(p, 'draggable') === true) return p; if (is(p, '[draggable=false]')) return null; } return null; };
  function carries({ from, on }) { kit.begin(from); const e = byRef(on); return { carried: !!(e && carried(e)), next: kit.next() }; }
  /** The events that a browser sends when it carries something, for one that starts to and never lets go. */
  async function carry({ from, on, to, keys }) {
    kit.begin(from);
    const e = byRef(on) && carried(byRef(on)), t = byRef(to); if (!e || !t) return { no: 'gone', next: kit.next() };
    const data = new DataTransfer(), tell = (target, type, b) => target.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: type !== 'dragend' && type !== 'dragleave', composed: true, view: window, dataTransfer: data, clientX: b.x, clientY: b.y, button: 0, buttons: type === 'drop' || type === 'dragend' ? 0 : 1, ...keys }));
    const from_ = middle(boxOf(e)); let taken = false;
    if (!tell(e, 'dragstart', from_)) return { no: 'refused', next: kit.next() };
    await frame(); tell(e, 'drag', from_);
    into(t); await still(t);
    const at = middle(seen(t)); let target = document.elementFromPoint(at.x, at.y); if (!target || !inside(t, target) && !inside(target, t)) target = t;
    tell(target, 'dragenter', at);
    for (let n = 0; n < 3; n++) { taken = !tell(target, 'dragover', at); await frame(); }
    tell(target, taken ? 'drop' : 'dragleave', at); tell(e, 'dragend', at);
    return { taken, next: kit.next() };
  }

  // ------------------------------------------------------------------ what scrolls

  const root = () => document.scrollingElement || document.documentElement;
  const page = e => e === root() || e === document.body || e === document.documentElement;
  const goes = (e, d) => {
    const s = styleOf(e), far = d === 'y' ? e.scrollHeight - e.clientHeight : e.scrollWidth - e.clientWidth;
    if (far <= 1) return false;
    const o = d === 'y' ? s.overflowY : s.overflowX;
    return page(e) ? o !== 'hidden' && o !== 'clip' : o === 'auto' || o === 'scroll' || o === 'overlay';
  };
  function scrolls(e, d) {
    if (e) {
      for (let p = e; p; p = up(p)) if (goes(p, d)) return p;
      return [...e.querySelectorAll('*')].find(k => goes(k, d)) || null;
    }
    if (goes(root(), d)) return root();
    // Many applications scroll a box and never the page.
    let best = null, most = 0;
    for (const k of document.querySelectorAll('*')) { if (!goes(k, d)) continue; const b = seen(k), size = b.empty ? 0 : (b.x1 - b.x0) * (b.y1 - b.y0); if (size > most) { most = size; best = k; } }
    return best;
  }
  const state = e => ({ x: e.scrollLeft, y: e.scrollTop, mostX: e.scrollWidth - e.clientWidth, mostY: e.scrollHeight - e.clientHeight, width: page(e) ? innerWidth : e.clientWidth, height: page(e) ? innerHeight : e.clientHeight });
  let scrolled = null;
  /** The box that is meant: the one around a thing, or the page, or what scrolls in place of it. And where the wheel reaches it. */
  function scroller({ from, on, direction }) {
    kit.begin(from);
    const e = on ? byRef(on) : null; if (on && !e) return { no: 'gone', next: kit.next() };
    scrolled = scrolls(e, direction);
    if (!scrolled) return { no: 'none', next: kit.next() };
    const b = page(scrolled) ? screenOf() : seen(scrolled);
    return { ...state(scrolled), at: b.empty ? { x: innerWidth / 2, y: innerHeight / 2 } : middle(b), page: page(scrolled) || undefined, next: kit.next() };
  }
  /** Where it stands now, and has stood for two looks. */
  async function stands({ from }) {
    kit.begin(from); if (!scrolled?.isConnected) return { no: 'gone', next: kit.next() };
    for (let n = 0, was = state(scrolled); n < 40; n++) { await frame(); const now = state(scrolled); if (n > 1 && now.x === was.x && now.y === was.y) break; was = now; }
    return { ...state(scrolled), next: kit.next() };
  }
  function scrollTo({ from, x, y }) { kit.begin(from); scrolled?.scrollTo({ left: x, top: y, behavior: 'instant' }); return { ...(scrolled ? state(scrolled) : { no: 'gone' }), next: kit.next() }; }

  return { spot, edge, lies, chosen, chooseWords, carries, carry, scroller, stands, scrollTo };
}
