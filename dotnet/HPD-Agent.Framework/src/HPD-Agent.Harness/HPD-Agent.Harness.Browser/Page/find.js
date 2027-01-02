// Finds things on a page by their words, among what the reader shows: what a person sees, with the same roles and names. A function of the reader's kit.
(kit) => {
  const { T, words, plain, quote, tag, is, styleOf, up, inside, boxOf, childrenOf, hidden, refOf, byRef, read, screenOf } = kit;
  const CELLS = /^(td|th|dd|dt)$/, ITEMS = new Set(['row', 'listitem', 'article', 'treeitem', 'option', 'menuitem', 'comment']);
  const lower = s => { const l = s.toLowerCase(); return l.length === s.length ? l : [...s].map(c => c.toLowerCase().length === c.length ? c.toLowerCase() : c).join(''); };   // places stay right
  const same = s => lower(words(s));

  let index = null;                    // of the last reading; a pattern is looked for in two calls

  /** The page as one text, and its things with where they are in it. A line for each block, so that a pattern does not go from one into the next. */
  function build(root, unseen) {
    const things = [], frames = []; let text = '', gap = false, line = true, heading = null;
    const add = s => { s = words(s); if (!s) return; if (!line && gap) text += ' '; text += s; gap = false; line = false; };
    const end = () => { if (!line) { text += '\n'; line = true; } gap = false; };
    (function walk(n, above) {
      if (!n) return;
      if (n.text !== undefined) { if (/^\s/.test(n.text)) gap = true; add(n.text); if (/\s$/.test(n.text)) gap = true; return; }
      if (n.block) end();
      const t = { e: n.e, role: n.role, name: n.name || '', states: n.states || [], control: !!n.control, heading, above, order: things.length };
      things.push(t);
      const from = text.length + (gap && !line ? 1 : 0);
      if (n.frame) frames.push({ ref: refOf(n.e), at: t.order, sight: !!n.sight });
      const before = text.length;
      for (const k of n.kids || []) walk(k, t);
      if (n.role && text.length === before) { add(t.name); }
      if (n.control && n.e) { const v = kit.valueOf(n.e, n.role); if (v && words(v) !== words(t.name)) { gap = true; add(v); } }
      t.from = Math.min(from, text.length); t.to = text.length;
      if (n.role === 'heading') heading = t;
      if (n.block) end(); else if (/^(row|cell|columnheader|rowheader)$/.test(n.role)) gap = true;
    })(read(root, screenOf(), unseen), null);
    return { text, low: lower(text).replace(/\n/g, ' '), things, frames };
  }

  const innermost = list => { const outer = new Set(); for (const t of list) for (let p = t.above; p && !outer.has(p); p = p.above) outer.add(p); return list.filter(t => !outer.has(t)); };

  /** What holds the words from one place to another, and nothing smaller does: the control they are of, when they are of one. */
  function holder(ix, from, to) {
    let best = null;
    for (const t of ix.things) if (t.from <= from && t.to >= to && (!best || t.to - t.from <= best.to - best.from)) best = t;
    for (let p = best; p; p = p.above) if (p.control) return p;
    return best;
  }

  function holders(ix, text) {
    const need = same(text), found = new Set();
    // The innermost ones, without asking each thing about each place: of many places, only the things around them.
    // Whole words before parts of them: Ada is not Adam.
    const edge = c => !c || !/[\p{L}\p{N}]/u.test(c), part = new Set();
    for (let at = ix.low.indexOf(need); need && at >= 0 && found.size + part.size < 5000; at = ix.low.indexOf(need, at + need.length)) {
      const h = holder(ix, at, at + need.length); if (h) (edge(ix.low[at - 1]) && edge(ix.low[at + need.length]) ? found : part).add(h);
    }
    return [...(found.size ? found : part)].sort((a, b) => a.order - b.order);
  }

  /** All that fit the words, and of those what has exactly this name. Without in and nth. */
  function fits(ix, on) {
    let list = ix.things.filter(t => t.e);
    if (on.ref) { const e = byRef(on.ref); list = list.filter(t => t.e === e); }
    const role = on.role && (on.role in T.aria ? T.aria[on.role] : on.role), name = on.name && same(on.name), text = on.text && same(on.text);
    if (role) list = list.filter(t => t.role === role);
    if (on.state) list = list.filter(t => t.states.includes(on.state));
    if (name) list = list.filter(t => t.role && lower(words(t.name)).includes(name));
    if (text) {
      if (role || name || on.state || on.ref) list = innermost(list.filter(t => ix.low.slice(t.from, t.to).includes(text) || lower(words(t.name)).includes(text)));
      else {
        list = holders(ix, on.text);
        // Words that are not on the page as text: the name of a picture, or of a button with an icon.
        const named = ix.things.filter(t => t.role && t.control && lower(words(t.name)).includes(text) && !list.some(l => l === t || inside(t.e, l.e)));
        list = [...list, ...named].sort((a, b) => a.order - b.order);
      }
    }
    return list.map(t => ({ t, exact: !name || lower(words(t.name)) === name }));
  }

  // Two rows or cards of one kind: what is in the one is not in the other, whatever holds both.
  const shape = e => new Set([...Element.prototype.querySelectorAll.call(e, '*')].slice(0, 200).map(tag));
  function alike(a, b) {
    if (tag(a) !== tag(b) || CELLS.test(tag(a))) return false;
    if (tag(a) === 'li' || tag(a) === 'tr') return true;
    const x = shape(a), y = shape(b), both = [...x].filter(s => y.has(s)).length;
    return both > 0 && both / (x.size + y.size - both) >= 0.5;
  }

  /**
   * Those that are in the smallest row, card or part that also holds this. From the thing outwards, until something around it has one. It ends where an item ends:
   * the button beside another product is not this one's, also when this one has none.
   */
  function near(ix, list, marks) {
    const es = new Map(list.map(c => [c.t.e, c])), found = [];
    const within = p => list.filter(c => inside(p, c.t.e));
    for (const { t: mark } of marks) {
      for (let p = mark.e, from = null; p; from = p, p = up(p)) {
        const here = within(p);
        if (!here.length) { if (ITEMS.has(kit.roleOf(p)) || /^(li|tr)$/.test(tag(p))) break; continue; }
        const way = c => { let k = c.t.e; while (k && up(k) !== p) k = up(k); return k; };
        // When one of its own kind has what is looked for, this one is an item and has none.
        const other = from && here.some(c => { const k = way(c); return k && k !== from && es.get(p) !== c && alike(from, k); });
        found.push({ p, own: other ? here.filter(c => es.get(p) === c) : here });
        break;
      }
    }
    // A word can be there twice, in the row and over the table: the smaller place counts.
    const small = found.filter(f => f.own.length && !found.some(g => g !== f && g.own.length && g.p !== f.p && inside(f.p, g.p)));
    const out = new Set(small.flatMap(f => f.own));
    return list.filter(c => out.has(c));
  }

  const USES = {
    file: t => is(t.e, 'input[type=file]'),
    press: t => t.control,
    write: t => is(t.e, 'input:not([type=checkbox], [type=radio], [type=button], [type=submit], [type=reset], [type=image]), textarea, select') || t.e.isContentEditable || /^(textbox|combobox|listbox|spinbutton|slider)$/.test(t.role) || !!t.e.getAttribute?.('aria-haspopup')?.match(/^(listbox|true)$/),
    tick: t => /^(checkbox|radio|switch)$/.test(t.role) || /^menuitem(checkbox|radio)$/.test(t.e.getAttribute('role') || ''),
  };

  /** What is meant. use: what for (press, write or tick), which decides between things of one name. all: also what only has a part of the name, after what has all of it. */
  function resolve(ix, on, all, use) {
    let list = fits(ix, on);
    // Without a field for files it is the button that asks for one.
    if (use === 'file' && !list.some(c => USES.file(c.t))) use = 'press';
    // "Login" is the form, its heading and its button. Who wants to press means what can be pressed.
    const fit = use && list.filter(c => USES[use](c.t));
    if (fit?.length) {
      // What has all of the name and cannot be pressed stands against what can and has a part of it: nobody knows which was meant. Only a field can be written in.
      const whole = use === 'press' ? list.filter(c => c.exact) : [];
      list = fit.some(c => c.exact) || !whole.length ? fit : [...whole, ...fit].map(c => ({ ...c, exact: true }));
    }
    if (on.in) { const marks = resolve(ix, { ...on.in, nth: on.in.nth }, false); list = near(ix, list.filter(c => !marks.some(m => m.t === c.t)), marks); }
    const exact = list.filter(c => c.exact);
    if (exact.length) list = all ? [...exact, ...list.filter(c => !c.exact)] : exact;
    if (on.nth !== undefined && on.nth !== null && !on.top) list = list.slice(on.nth, on.nth + 1);
    return list;
  }

  /** A thing as it is told to somebody: what it is, the words around it when its own do not tell it from others, the heading over it. */
  function tell(ix, t, links, range) {
    const own = words(ix.text.slice(t.from, t.to)), name = words(t.name), out = { ref: refOf(t.e) };
    if (t.role) out.role = t.role; if (name) out.name = name.length > T.nameChars ? name.slice(0, T.nameChars).trimEnd() + '…' : name;
    const cut = (from, to) => { from = Math.max(0, from); to = Math.min(ix.text.length, to); return (from > 0 ? '…' : '') + words(ix.text.slice(from, to)) + (to < ix.text.length ? '…' : ''); };
    let said = range && (own.length > 160 || own === name) ? null : own;
    if (range && !said) said = own === name && own.length < 160 ? null : cut(Math.max(t.from, range[0] - 70), Math.min(t.to, range[1] + 70));
    if (!said || said === name) {
      said = null;
      for (let p = t.above; p; p = p.above) { const all = words(ix.text.slice(p.from, p.to)); if (all.length > name.length + 2) { if (all.length <= 400 && p.above) said = all.length > 160 ? cut(t.from - 70, t.to + 70) : all; break; } }
    }
    if (said && said !== name) out.text = plain(said.length > 200 ? said.slice(0, 200).trimEnd() + '…' : said);
    if (out.name) out.name = plain(out.name);
    // The same words, as they can be looked for: of the smallest place around it that has others than its own.
    for (let p = t.above; p; p = p.above) {
      const all = words(ix.text.slice(p.from, p.to)); if (all.length <= own.length + 1) continue;
      const a = Math.max(p.from, t.from - 40), b = Math.min(p.to, t.to + 40), part = words(ix.text.slice(a, b));
      const near = (a > p.from ? part.replace(/^\S*\s/, '') : part).slice(0, 100); out.near = b < p.to || part.length > 100 ? near.replace(/\s\S*$/, '') : near; break;
    }
    if (t.heading && t.heading !== t && t.heading.name) out.under = plain(words(t.heading.name));
    const r = boxOf(t.e); out.screen = Math.round(((r.y0 + window.scrollY) / window.innerHeight + 1) * 10) / 10;
    if (links) { const a = is(t.e, '[href]') ? t.e : Element.prototype.querySelector.call(t.e, 'a[href]'); if (a) out.address = a.href; }
    out.at = t.order;
    return out;
  }

  const answer = ix => ({ ...kit.about(), frames: ix.frames, next: kit.next() });
  const top = () => document.body || document.documentElement;

  return {
    /**
     * Everything that fits, for who looks. on: by words. ranges: places in the text of the last call with text: true, where a pattern fitted.
     * limit: how many are told of; how many there are is told too.
     */
    find({ from, unseen, on, text, ranges, limit, links }) {
      kit.begin(from);
      if (ranges && !index) return { error: 'replaced', next: kit.next() };      // another document: the places are not of this one
      if (!ranges) index = build(top(), unseen);
      if (text) return { ...answer(index), text: index.text };
      let list = on ? resolve(index, { ...on, top: true }, true) : null, where = new Map();
      if (ranges) {
        const held = new Map();
        for (const [a, b] of ranges) { const h = holder(index, a, b); if (h && !held.has(h)) held.set(h, [a, b]); }
        if (list) { const keep = list.filter(c => ranges.some(([a, b]) => c.t.from <= a && c.t.to >= b)); list = keep; for (const c of keep) where.set(c.t, ranges.find(([a, b]) => c.t.from <= a && c.t.to >= b)); }
        else { list = [...held.keys()].sort((a, b) => a.order - b.order).map(t => ({ t, exact: true })); where = held; }
      } else if (on.text && !on.role) for (const c of list) { const at = index.low.indexOf(same(on.text), c.t.from); if (at >= 0 && at < c.t.to) where.set(c.t, [at, at + same(on.text).length]); }
      const out = { ...answer(index), total: list.length, found: list.slice(0, limit).map(c => ({ ...tell(index, c.t, links, where.get(c.t)), exact: c.exact })) };
      return { ...out, next: kit.next() };
    },

    /** The one thing that is meant, or those it could be. */
    which({ from, unseen, on, limit, use }) {
      kit.begin(from);
      if (on.ref && !on.role && !on.name && !on.text && !on.state && !on.in) {
        const e = byRef(on.ref);
        if (e) return { ...kit.about(), frames: [], total: 1, found: [{ ref: on.ref, exact: true, hidden: hidden(e), at: 0 }], next: kit.next() };
      }
      index = build(top(), unseen);
      const list = resolve(index, { ...on, top: true }, false, use), known = on.ref ? byRef(on.ref) : undefined;
      const out = { ...answer(index), gone: on.ref ? !known : undefined, total: list.length, found: list.slice(0, limit).map(c => ({ ...tell(index, c.t), exact: c.exact })) };
      // Nothing fits: what comes near, so that nobody has to look for it.
      if (!list.length && !on.ref) {
        const some = [on.name && { text: on.name }, on.in && { ...on, in: undefined, nth: undefined }, on.role && { role: on.role }].filter(Boolean).map(o => resolve(index, { ...o, top: true }, true).filter(c => c.t.role && (c.t.control || !use)));
        out.near = (some.find(s => s.length && s.length < 200) || []).slice(0, 5).map(c => tell(index, c.t));
      }
      // It is there, and is something else by now.
      if (known && !list.length) { const t = index.things.find(t => t.e === known); if (t) out.now = tell(index, t); }
      return { ...out, next: kit.next() };
    },
  };
}
