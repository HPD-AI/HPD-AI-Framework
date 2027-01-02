// Finds what an element is one of, a table, a grid, a list or things that merely repeat, and gives its rows. A function of the reader's kit.
(kit) => {
  const { words, letters, plain, tag, attr, has, is, prop, closest, styleOf, up, kids, parent, kind, shadow, inside, boxOf, roleOf, nameOf, statesOf, valueOf, refOf } = kit;
  const query = (e, css) => Element.prototype.querySelector.call(e, css), queryAll = (e, css) => [...Element.prototype.querySelectorAll.call(e, css)];
  const visible = (e, o) => Element.prototype.checkVisibility.call(e, o);
  const text = Object.getOwnPropertyDescriptor(Node.prototype, 'textContent').get, raw = e => text.call(e) || '';
  const ITEMS = { list: ['listitem'], listbox: ['option'], tree: ['treeitem'], menu: ['menuitem'], menubar: ['menuitem'], tablist: ['tab'], radiogroup: ['radio'], feed: ['article'] };
  const NOTHING = /^(script|style|template|noscript|link|meta|br|hr|head|title|source|track|param|col|colgroup|caption)$/, DRAWN = 'img, svg, picture, canvas, video, iframe, input, select, textarea, button';
  const FIELD = /^(input|select|textarea)$/, CARD = 'h1, h2, h3, h4, h5, h6, [role=heading], img, picture, svg, a[href], button, input, select';

  // A list that was given is asked for again and again while it is scrolled or paged. What it was made of is kept, so that it stays the same one.
  const kept = new WeakMap();
  let split_, print_;                  // of one call

  // ------------------------------------------------------------------ what can be seen

  const scrolled = e => { for (let p = up(e); p && p !== document.body && p !== document.documentElement; p = up(p)) if (/auto|scroll/.test(styleOf(p).overflowX + styleOf(p).overflowY)) return true; return false; };
  /** Above or to the left of the page, where nobody can scroll to. In a box that scrolls it is only not in sight. */
  const away = (e, r) => r.x1 > r.x0 && (r.x1 + window.scrollX <= 0 || r.y1 + window.scrollY <= 0) && !scrolled(e);
  const elementsOf = e => { const out = []; for (const k of kids(e)) if (kind(k) === 1) { if (tag(k) === 'slot') out.push(...elementsOf(k)); else out.push(k); } return out; };
  function shown(e, depth = 0) {
    if (NOTHING.test(tag(e)) || attr(e, 'aria-hidden') === 'true') return false;
    if (styleOf(e).display === 'contents') return depth < 4 && elementsOf(e).some(k => shown(k, depth + 1));
    if (!visible(e, { visibilityProperty: true, opacityProperty: true })) return false;
    const r = boxOf(e);
    if (r.x1 - r.x0 < 1 || r.y1 - r.y0 < 1) return depth < 3 && styleOf(e).overflowY === 'visible' && elementsOf(e).some(k => shown(k, depth + 1));      // what it holds floats out of it
    return !away(e, r);
  }
  const says = e => /\S/.test(raw(e)) || !!shadow(e) || is(e, DRAWN) || !!query(e, DRAWN);

  // ------------------------------------------------------------------ the words of a cell or of an item

  const clean = s => words(s.replace(/[\uE000-\uF8FF]/g, ' '));        // letters of icon fonts
  const starry = r => { const w = r.x1 - r.x0, h = r.y1 - r.y0; return h > 4 && h <= 48 && w >= 2.5 * h; };      // a strip of stars
  const bare = new Set();              // kinds of elements that a style puts no text before or after: asking is slow
  function drawnBy(e) {
    const key = tag(e) + '.' + attr(e, 'class') + '<' + (parent(e) ? tag(parent(e)) + '.' + attr(parent(e), 'class') : '');
    if (bare.has(key)) return ['', ''];
    const out = ['::before', '::after'].map(part => { const s = styleOf(e, part), c = s.content; return !c || c[0] !== '"' || s.visibility !== 'visible' || s.display === 'none' ? '' : (/\/\s*"((?:[^"\\]|\\.)*)"$/.exec(c)?.[1] ?? c.slice(1, -1)); });
    if (!out[0] && !out[1]) bare.add(key);
    return out;
  }

  const cutOff = s => /^(absolute|fixed)$/.test(s.position) && /^rect\((0|1)px,? (0|1)px/.test(s.clip) || /^inset\((50|100)%/.test(s.clipPath);

  /** What a person reads in these elements, in order, with sep where one block ends and the next begins. */
  function read(list, sep) {
    const parts = ['']; let last = null;
    const add = s => { parts[parts.length - 1] += s; }, cut = () => { if (parts.at(-1) !== '') parts.push(''); last = null; };
    const control = e => is(e, 'a[href], button, [role=button]');
    function walk(e, mute) {
      const t = tag(e);
      if (t === 'br') { add(' '); return; }
      if (NOTHING.test(t) && t !== 'caption') return;
      const s = styleOf(e), d = s.display;
      if (d === 'none' || s.contentVisibility === 'hidden' || +s.opacity < 0.05) return;
      mute = s.visibility !== 'visible';
      const inline = /^(inline|contents|ruby)/.test(d), out = /^(absolute|fixed)$/.test(s.position);
      if (d !== 'contents' && (out || s.overflowX !== 'visible' || s.clipPath !== 'none')) {
        const r = boxOf(e), tiny = (r.x1 - r.x0 < 2 || r.y1 - r.y0 < 2) && s.overflowX !== 'visible';
        if (tiny || cutOff(s) || away(e, r)) {
          // Words for those who listen. Where they say what a picture shows, and nothing else does, a person sees them too: 4.5 out of 5.
          const p = parent(e), said = words(raw(e));
          if (!mute && p && said.length <= 60 && /\d/.test(said) && words(raw(p)) === said && starry(boxOf(p))) { cut(); add(said); cut(); }
          return;
        }
      }
      if (attr(e, 'aria-hidden') === 'true') {
        // Said twice: once in pieces for the eye, once whole for the ear. The whole one is the better.
        const key = letters(raw(e)), twin = key && parent(e) && elementsOf(parent(e)).find(k => k !== e && attr(k, 'aria-hidden') !== 'true' && letters(raw(k)) === key);
        if (twin) { const r = boxOf(twin), k = styleOf(twin); if (!mute && (!shown(twin) || +k.opacity < 0.05 || r.x1 - r.x0 < 2 || r.y1 - r.y0 < 2 || cutOff(k))) add(' ' + raw(twin) + ' '); return; }      // when it is there to be read, it is read there
        if (/icon|symbol|awesome/i.test(s.fontFamily)) return;
      }
      if (FIELD.test(t)) {
        const v = is(e, 'input[type=hidden]') ? '' : is(e, 'input[type=button], input[type=submit], input[type=reset]') ? nameOf(e, 'button') : valueOf(e, roleOf(e));
        if (v && !mute) add(' ' + v + ' ');
        return;
      }
      if (/^(img|svg|canvas|video|audio|iframe|object|embed|picture)$/.test(t) || attr(e, 'role') === 'img') {
        if (t === 'picture') { for (const k of elementsOf(e)) walk(k, mute); return; }
        const name = mute ? '' : nameOf(e, 'image');
        if (/\d/.test(name) && name.length <= 60 && starry(boxOf(e))) { add(' ' + name + ' '); }
        return;
      }
      // Two links without a space between them, or two things with a gap, are two words.
      if (!inline) cut();
      else if (/^inline-/.test(d)) add(' ');
      else if (last && /\S$/.test(parts.at(-1)) && (control(last) && control(e) || apart(last, e))) add(' ');
      const [before, after] = drawnBy(e), quiet = mute || parseFloat(s.fontSize) === 0;
      if (before && !quiet) add(before);
      const own = t === 'details' && !has(e, 'open') ? elementsOf(e).filter(k => tag(k) === 'summary').slice(0, 1) : kids(e);
      last = null;
      for (const k of own) {
        if (kind(k) === 3) { if (!quiet) { add(k.data); if (/\S/.test(k.data)) last = null; } }
        else if (kind(k) === 1) { walk(k, mute); last = k; }
      }
      if (after && !quiet) add(after);
      if (!inline) cut(); else if (/^inline-/.test(d)) add(' ');
      last = null;
    }
    for (const e of list) { cut(); walk(e, false); }
    return parts.map(clean).filter(p => /[^\s|•·∙,;/–—-]/.test(p)).join(sep).replace(/\|(\s*\|)+/g, '|').replace(/^\s*\|\s*|\s*\|\s*$/g, '');
  }
  /** With a gap, or of two kinds: a name and its number, and not the first letter of a word or the cents of a price. */
  function apart(a, b) {
    const r = boxOf(a), q = boxOf(b), s = words(raw(a)), t = words(raw(b));
    if (r.x1 > r.x0 && q.x1 > q.x0 && (q.x0 - r.x1 > 2 || q.y0 >= r.y1)) return true;
    return s.length > 1 && t.length > 1 && (tag(a) !== tag(b) || attr(a, 'class') !== attr(b, 'class')) && /[\p{L}\p{N}]$/u.test(s) && /^[\p{L}\p{N}\p{Sc}]/u.test(t) && !(/\d$/.test(s) && /^\d/.test(t));
  }

  /** What a cell shows that has no words: a tick, a chosen box, the names of its icons. */
  function signs(e) {
    const out = [], had = [];
    for (const k of [e, ...queryAll(e, 'img, svg, [role], input, button, a[href], [aria-label]')]) {
      if (k === e && !is(e, 'img, input, button') || had.some(x => inside(x, k)) || out.length >= 6) continue;
      const r = roleOf(k), box = tag(k) === 'input';       // a box that is drawn by the page lies there clear as glass
      if (k !== e && !visible(k, { visibilityProperty: true, opacityProperty: !box })) continue;
      if (/^(checkbox|radio|switch)$/.test(r)) { const s = statesOf(k); if (s.includes('checked')) out.push('checked'); continue; }
      if (!/^(image|button|link|status|progressbar|meter)$/.test(r) || box) continue;
      const name = nameOf(k, r);
      if (name) { had.push(k); if (!out.includes(name)) out.push(name); }
    }
    return out.join(' ');
  }
  const cellText = (e, sep = ' ') => plain(read([e], sep) || (says(e) ? clean(signs(e)) : ''));

  const hrefOf = a => { const h = prop(a, 'href'); return typeof h === 'string' ? h : new URL(h?.baseVal || '', document.baseURI).href; };      // in a drawing it is an object

  /** Where a row leads: the link that holds its heading, or else its largest words, or else its first. */
  function linkOf(list) {
    const around = closest(list[0], 'a[href]');
    if (around) return hrefOf(around);
    let all = list.flatMap(e => queryAll(e, 'a[href]'));
    if (!all.length) for (const e of list) (function deep(n) { for (const k of elementsOf(n)) { if (is(k, 'a[href]')) all.push(k); else deep(k); } })(e);
    all = all.filter(a => !/^\s*(javascript:|#)/i.test(attr(a, 'href')) && visible(a, { visibilityProperty: true, opacityProperty: true }));
    const H = 'h1, h2, h3, h4, h5, h6, [role=heading]', said = all.filter(a => letters(raw(a)));
    const head = said.find(a => closest(a, H) && list.some(e => inside(e, closest(a, H))) || query(a, H));
    if (head) return hrefOf(head);
    let best = null, size = 0;
    for (const a of said.slice(0, 12)) { const s = parseFloat(styleOf(a).fontSize) || 0; if (s > size * 1.2) { best = a; size = s; } }
    return best || all[0] ? hrefOf(best || all[0]) : undefined;
  }

  // ------------------------------------------------------------------ alike

  /** What an element is made of: its own tag and classes, those within it, and how wide it is. */
  function printOf(e) {
    let p = print_.get(e);
    if (p) return p;
    const classes = x => (attr(x, 'class') || '').split(/\s+/).filter(Boolean).map(c => c.replace(/\d+/g, '0'));
    const tags = new Set(), inner = new Set(); let left = 40;
    (function walk(x, depth) {
      for (const k of elementsOf(x)) {
        if (left-- <= 0) return;
        const t = tag(k);
        if (/^(script|style|template|br)$/.test(t)) { left++; continue; }
        tags.add(depth + tag(x).replace(tag(e), '^') + '>' + t);
        for (const c of classes(k)) inner.add(c);
        if (depth < 3 && t !== 'svg') walk(k, depth + 1);
      }
    })(e, 1);
    const r = boxOf(e);
    p = { tag: tag(e), classes: new Set(classes(e)), tags, inner, width: Math.round(r.x1 - r.x0) };
    p.key = [p.tag, [...p.classes].join('.'), [...tags].join(), [...inner].join('.'), Math.round(p.width / 8)].join('|');
    print_.set(e, p);
    return p;
  }
  const common = (a, b) => { let n = 0; for (const x of a) if (b.has(x)) n++; return n; };
  const jaccard = (a, b) => { const n = common(a, b); return a.size + b.size ? n / (a.size + b.size - n) : 1; };
  const builtAs = (a, b) => { const t = jaccard(a.tags, b.tags); return a.inner.size + b.inner.size ? Math.max(t, (t + jaccard(a.inner, b.inner)) / 2) : t; };
  const named = (a, b) => a.classes.size + b.classes.size ? common(a.classes, b.classes) / Math.max(1, Math.min(a.classes.size, b.classes.size)) : null;
  const wide = (a, b) => a.width && b.width ? Math.min(a.width, b.width) / Math.max(a.width, b.width) : a.width === b.width ? 1 : 0;
  function alike(a, b) {
    if (a.tag !== b.tag) return 0;
    if (a.key === b.key) return 1;
    const built = builtAs(a, b), name = named(a, b);
    if (built < 0.25) return 0;
    return name === null ? 0.7 * built + 0.3 * wide(a, b) : 0.35 * name + 0.45 * built + 0.2 * wide(a, b);
  }
  const ALIKE = 0.55;

  /** The children of an element in groups of what is alike; what comes in turns (a term and its meaning, a title row and a row under it) is one item together. */
  function split(p) {
    let s = split_.get(p);
    if (s) return s;
    split_.set(p, s = { groups: [], of: new Map() });
    if (/^(svg|select|p)$/.test(tag(p))) return s;
    if (tag(p) === 'tr' && ([...p.cells].filter(isRich).length <= p.cells.length / 2 || isData(closest(p, 'table')))) return s;      // the cells of a row are not things, but old pages put cards in them
    const all = elementsOf(p).filter(k => shown(k) && says(k));
    if (all.length < 2) return s;
    const give = (items, leader) => { const g = { items, leader, p }; s.groups.push(g); for (const i of items) for (const e of i) s.of.set(e, g); return g; };
    if (tag(p) === 'dl' && all.some(k => tag(k) === 'dt')) {
      const items = [];
      for (const k of all) { if (tag(k) === 'dt' && (!items.length || items.at(-1).some(x => tag(x) === 'dd'))) items.push([k]); else if (items.length) items.at(-1).push(k); }
      give(items, printOf(items[0][0])); s.turns = true;
      return s;
    }
    // Words of its own between them: it is a sentence with links in it.
    let own = 0; for (const n of kids(p)) if (kind(n) === 3) own += letters(n.data).length;
    if (own > 12 && own > raw(p).length / 10) return s;

    // The commonest kind leads the first group, so that it does not matter which of them was pointed at.
    const kinds = new Map();
    all.forEach((e, i) => { const q = printOf(e), k = kinds.get(q.key); if (k) k.list.push(i); else kinds.set(q.key, { q, list: [i] }); });
    const ids = new Array(all.length), leaders = [];
    for (const k of [...kinds.values()].sort((a, b) => b.list.length - a.list.length || a.list[0] - b.list[0])) {
      let id = -1, top = ALIKE;
      leaders.forEach((l, i) => { const a = alike(l, k.q); if (a >= top && (id < 0 || a > top)) { id = i; top = a; } });
      if (id < 0) { if (leaders.length > 60) id = 60; else { id = leaders.length; leaders.push(k.q); } }
      for (const i of k.list) ids[i] = id;
    }
    const count = id => ids.reduce((n, x) => n + (x === id), 0), first = ids.findIndex(id => count(id) >= 3);
    if (leaders.length > 1 && first >= 0) {
      const turns = [];
      for (let i = first; i < all.length; i++) { if (ids[i] === ids[first]) turns.push([i]); else turns.at(-1).push(i); }
      const how = t => t.map(i => ids[i]).join(), tally = {};
      for (const t of turns) tally[how(t)] = (tally[how(t)] || 0) + 1;
      const usual = Object.keys(tally).sort((a, b) => tally[b] - tally[a])[0], size = usual.split(',').length;
      if (size > 1 && size <= 6 && tally[usual] >= 3 && tally[usual] >= 0.8 * (turns.length - 1)) {
        const end = turns.at(-1); if (how(end).startsWith(usual)) end.length = size;      // what follows the last is not of it
        give(turns.map(t => t.map(i => all[i])), leaders[ids[first]]); s.turns = true;
        return s;
      }
    }
    leaders.forEach((l, id) => give(all.filter((e, i) => ids[i] === id).map(e => [e]), l));
    return s;
  }

  // ------------------------------------------------------------------ tables

  const CELL = /^(cell|columnheader|rowheader)$/;
  const isTable = e => tag(e) === 'table' || has(e, 'role') ? /^(table|grid)$/.test(roleOf(e)) : false;
  function rowsIn(t) {
    if (tag(t) === 'table' && !query(t, '[role=row]')) return [...t.rows].map(e => ({ e, cells: [...e.cells] }));
    const out = [];
    const cells = (e, list) => { for (const k of elementsOf(e)) { if (CELL.test(roleOf(k))) list.push(k); else if (!isTable(k) && roleOf(k) !== 'row') cells(k, list); } return list; };
    (function walk(e) { for (const k of elementsOf(e)) { if (isTable(k)) continue; if (roleOf(k) === 'row') { const c = cells(k, []); out.push({ e: k, cells: c.length ? c : elementsOf(k) }); } else walk(k); } })(t);
    // A grid with columns that stay draws its rows in two or three pieces.
    const by = new Map(), one = [];
    for (const r of out) { const i = attr(r.e, 'aria-rowindex'), same = i && by.get(i); if (same) { same.cells.push(...r.cells); continue; } if (i) by.set(i, r); one.push(r); }
    if (one.length < out.length) for (const r of one) if (r.cells.every(c => has(c, 'aria-colindex'))) r.cells.sort((a, b) => attr(a, 'aria-colindex') - attr(b, 'aria-colindex'));
    return one;
  }

  /** Whether it is a table of things, and not one that puts the parts of a page in their places. */
  function isData(t) {
    if (!isTable(t)) return false;
    if (has(t, 'role')) {
      // One row with everything in it, one under the other, is a list that was given the wrong name.
      if (tag(t) === 'table') return true;
      const rows = rowsIn(t); return !(rows.length === 1 && rows[0].cells.length > 2 && !beside(rows[0].cells[0], rows[0].cells[1]));
    }
    if (t.tHead || t.caption || queryAll(t, 'th').some(h => closest(h, 'table') === t)) return true;
    const rows = rowsIn(t).filter(r => shown(r.e) && says(r.e)), some = rows.slice(0, 50);
    if (rows.length < 2 || some.some(r => query(r.e, 'table')) || [...t.tBodies].some(b => split(b).turns)) return false;
    const many = {}; for (const r of some) { const n = r.cells.reduce((s, c) => s + c.colSpan, 0); many[n] = (many[n] || 0) + 1; }
    const [n, times] = Object.entries(many).sort((a, b) => b[1] - a[1])[0];
    // One cell with words and others that only push it to its place.
    if (some.filter(r => r.cells.filter(c => letters(raw(c))).length > 1).length < some.length / 2) return false;
    return n > 1 && times >= 0.6 * some.length;
  }

  const isHead = c => attr(c, 'role') ? roleOf(c) === 'columnheader' : tag(c) === 'th' && !/^row/i.test(attr(c, 'scope') || '');
  const empty = c => !says(c);
  const heads = r => r.cells.some(c => isHead(c) && !empty(c)) && r.cells.every(c => isHead(c) || empty(c));
  const bold = c => { let e = c; for (let k; (k = elementsOf(e).find(x => letters(raw(x)) === letters(raw(e))));) e = k; return +styleOf(e).fontWeight >= 600; };

  function readTable(t, want) {
    let rows = rowsIn(t).filter(r => (shown(r.e) || r.cells.length && heads(r) && styleOf(r.e).display !== 'none') && r.cells.length && r.cells.some(c => !empty(c)));
    for (const r of rows) r.cells = r.cells.filter(c => styleOf(c).display !== 'none');
    rows = rows.filter(r => r.cells.length);
    inOrder(rows, r => r.e, 'aria-rowindex');
    // Every cell in its place, those that reach over several rows or columns too.
    let low = Infinity, high = 0;
    for (const r of rows) for (const c of r.cells) { const i = +attr(c, 'aria-colindex') || NaN; low = Math.min(low, i); high = Math.max(high, i); }
    const indexed = high - low < 1000;         // not when one of them has none, or says something wild
    const open = [], spanOf = c => /^t[dh]$/.test(tag(c)) ? c.colSpan : +attr(c, 'aria-colspan') || 1, most = Math.max(1, ...rows.slice(0, 200).filter(r => r.cells.length > 1).map(r => r.cells.reduce((s, c) => s + spanOf(c), 0)));
    let width = 0;
    for (const r of rows) {
      r.at = []; let x = 0;
      const pass = () => { while (open[x]?.left > 0) { r.at[x] = open[x].c; open[x].left--; x++; } };
      for (const c of r.cells) {
        if (indexed) x = attr(c, 'aria-colindex') - low; else pass();
        const native = /^t[dh]$/.test(tag(c)), cols = Math.max(1, r.cells.length === 1 && most > 1 ? Math.min(most, spanOf(c)) : Math.min(1000, spanOf(c))), down = native ? c.rowSpan || Infinity : +attr(c, 'aria-rowspan') || 1;
        for (let i = 0; i < cols; i++, x++) { r.at[x] = c; open[x] = { c, left: indexed ? 0 : down - 1 }; }
      }
      if (!indexed) { pass(); for (let i = x; i < open.length; i++) if (open[i]?.left > 0) { r.at[i] = open[i].c; open[i].left--; } }
      width = Math.max(width, r.at.length);
    }
    const whole = r => {               // one that stands over or between the others, over all of the width or nearly
      const own = width > 1 ? r.at.filter(c => c && !empty(c)) : [];
      return own.length > 0 && own.every(c => c === own[0]) && (own.length === width || own.length > 1 && own.length >= width - 1 && isHead(own[0]));
    };
    let n = 0;
    const inHead = r => { const s = parent(r.e); return !!s && tag(s) === 'thead' && !r.cells.every(empty); };
    while (n < rows.length && (heads(rows[n]) || inHead(rows[n])) && !(whole(rows[n]) && rows.slice(0, n).some(r => !whole(r)))) n++;
    if (n === rows.length && n > 1 && !rows.every(inHead)) n = 1;
    if (!n && rows.length > 2 && rows[0].cells.length > 1 && !whole(rows[0]) && rows[0].cells.every(c => empty(c) || bold(c)) && !rows[1].cells.every(c => empty(c) || bold(c))) n = 1;
    let head = rows.slice(0, n).filter(r => !whole(r));
    if (head.length) while (n < rows.length - 1 && !rows[n].cells.some(c => letters(raw(c))) && rows[n].cells.filter(c => query(c, 'input, select, button')).length > rows[n].cells.length / 2) n++;      // the fields that filter the columns
    if (!head.length) n = 0;           // only a title over it all: that is a row like others
    // What was called so again in the middle is no row.
    const say = r => r.cells.map(c => letters(raw(c))).join('|'), again = new Set(head.map(say));
    const body = rows.slice(n).filter(r => !(again.size && heads(r) && again.has(say(r))) && shown(r.e));
    const last = body.length > 1 && onlyControl(body.at(-1).e); if (last && (isWord(MORE, last) || isWord(NEXT, last))) body.pop();
    let columns, pick = null, missing = [];
    if (head.length) {
      const name = c => { const all = read([c], ' '); return FIELD.test(tag(c)) || query(c, 'input, select, textarea') && !letters(raw(c)) ? '' : all || clean(attr(c, 'aria-label') || raw(c) || signs(c)); };
      const names = new Map(), of = c => { if (!names.has(c)) names.set(c, name(c)); return names.get(c); };
      columns = Array.from({ length: width }, (_, x) => plain([...new Set(head.map(r => r.at[x]).filter(Boolean))].map(of).filter((s, i, a) => s && a.indexOf(s) === i).join(' / ')));
      if (columns.every(c => !c)) columns = undefined;
    }
    if (want?.length) {
      const key = s => letters(s) || words(s).toLowerCase();
      for (const w of want) {
        const k = key(w), find = f => (columns || []).flatMap((c, x) => f(c, x) ? [x] : []);
        let hit = find(c => key(c) === k); if (!hit.length) hit = find(c => c.split(' / ').some(s => key(s) === k)); if (!hit.length && k) hit = find(c => key(c).includes(k)).slice(0, 1);
        if (hit.length) (pick ||= []).push(...hit); else missing.push(w);
      }
      if (pick) columns = pick.map(x => columns[x]);
    }
    const single = width === 1 && !columns, places = pick || Array.from({ length: width }, (_, x) => x);
    return {
      columns, missing, heads: rows.slice(0, n), items: body.map(r => [r.e]),
      cells: i => { const r = body[i]; if (whole(r)) return [cellText(r.at.find(c => c && !empty(c)))]; const texts = new Map(); return places.map(x => { const c = r.at[x]; if (!c) return ''; if (!texts.has(c)) texts.set(c, cellText(c, single ? ' | ' : ' ')); return texts.get(c); }); },
    };
  }

  /** Lists that draw only what is in sight use their rows again, and then they stand in the page in any order. */
  function inOrder(rows, of, index) {
    if (rows.length < 2) return;
    if (rows.every(r => +attr(of(r), index) > 0)) { rows.sort((a, b) => attr(of(a), index) - attr(of(b), index)); return; }
    if (!/absolute/.test(styleOf(of(rows[0])).position) || !/absolute/.test(styleOf(of(rows[1])).position)) return;
    const at = new Map(rows.map(r => [r, boxOf(of(r))]));
    rows.sort((a, b) => { const p = at.get(a), q = at.get(b); return Math.abs(p.y0 - q.y0) > 2 ? p.y0 - q.y0 : p.x0 - q.x0; });
  }

  // ------------------------------------------------------------------ lists that say they are, and things that repeat

  const listRole = e => attr(e, 'role') === 'feed' ? 'feed' : roleOf(e) in ITEMS ? roleOf(e) : null;
  /** The items of something that says it is a list. Null when it has none, as a list without items is only said to be one. */
  function listed(e) {
    const role = listRole(e);
    if (!role || tag(e) === 'dl' || tag(e) === 'select') return null;
    let all = [], n = 0;
    (function walk(x) { for (const k of elementsOf(x)) { n++; if (ITEMS[role].includes(roleOf(k))) all.push(k); else if (!listRole(k) && !isTable(k)) walk(k); } })(e);
    if (!all.length) return null;
    all = all.filter(k => shown(k) && says(k));
    if (!all.length) return { items: [], p: e, list: e, marked: true };
    // What is unlike all others is an advert or a button for more.
    const kinds = new Map(); for (const k of all) { const q = printOf(k); kinds.set(q.key, { q, n: (kinds.get(q.key)?.n || 0) + 1 }); }
    const lead = [...kinds.values()].sort((a, b) => b.n - a.n)[0].q;
    let items = all;
    if (all.length > 3) { const odd = new Set(all.filter(k => { const q = printOf(k); return q.key !== lead.key && named(q, lead) === 0 && builtAs(q, lead) < 0.2; })); if (odd.size <= all.length * 0.3) items = all.filter(k => !odd.has(k)); }
    if (items.length > 1) { const c = onlyControl(items.at(-1)); if (c && (isWord(MORE, c) || isWord(NEXT, c))) items = items.slice(0, -1); }
    return { items: items.map(k => [k]), p: e, list: e, marked: true, leader: lead };
  }
  const onlyControl = e => { const c = is(e, 'a[href], button') ? e : query(e, 'a[href], button, [role=button]'); return c && letters(raw(c)) === letters(raw(e)) ? c : null; };

  const sizeOf = e => raw(e).replace(/\s+/g, ' ').trim().length || 10 * queryAll(e, 'img, svg, canvas').length, sum = list => list.reduce((n, i) => n + i.reduce((m, e) => m + sizeOf(e), 0), 0);
  const leaves = (e, max = 40) => { const out = []; (function walk(x) { for (const k of kids(x)) { if (out.length >= max) return; if (kind(k) === 3) { const s = words(k.data); if (letters(s)) out.push(s); } else if (kind(k) === 1 && !NOTHING.test(tag(k))) walk(k); } })(e); return out; };
  /** A thing with a name and more to it, and not only a word or a link. */
  const isRich = e => tag(e) !== 'p' && leaves(e, 3).length > 1 && !!query(e, CARD) || leaves(e, 4).length > 3;
  const rich = g => { const some = g.items.slice(0, 7); return some.filter(i => i.length > 1 || isRich(i[0])).length > some.length / 2; };
  const beside = (a, b) => { const r = boxOf(a), q = boxOf(b); return Math.min(r.y1, q.y1) - Math.max(r.y0, q.y0) > Math.min(r.y1 - r.y0, q.y1 - q.y0) / 2; };

  const shape = s => { s = words(s); const d = (s.match(/\d/g) || []).length; return !s ? 'none' : d * 2 >= letters(s).length ? 'number' : d ? 'mixed' : s.length > 40 ? 'long' : 'word'; };
  const same = s => words(s).toLowerCase().replace(/\d+/g, '0');
  function fits(a, b) {                // how much two parts look like the same field of two things
    const p = printOf(a), q = printOf(b), s = raw(a), t = raw(b);
    return 0.3 * (p.tag === q.tag ? builtAs(p, q) : 0) + 0.25 * (named(p, q) ?? 1) + 0.2 * wide(p, q) + 0.25 * (same(s) === same(t) ? 1 : shape(s) === shape(t) ? 0.6 : 0);
  }
  /** The place in another item that is what `inner` is in this one. */
  function counterpart(item, inner, other) {
    const path = []; for (let x = inner; x && !item.includes(x); x = up(x)) path.unshift(x);
    let root = inner; while (root && !item.includes(root)) root = up(root);
    let at = other[item.indexOf(root)];
    for (const x of path) {
      if (!at) return null;
      const near = elementsOf(up(x)).filter(k => tag(k) === tag(x)).indexOf(x), list = elementsOf(at).filter(k => tag(k) === tag(x)), q = printOf(x);
      const key = attr(x, 'class'); at = (key && list.filter(k => attr(k, 'class') === key).length === 1 && list.find(k => attr(k, 'class') === key)) || list[near] || null;
      if (at && alike(q, printOf(at)) === 0 && q.tags.size > 1) return null;
    }
    return at;
  }

  /** Whether what repeats in here is only the parts of one thing that repeats itself: the three links of a card, the cells of a row. */
  function onlyParts(g, outer, item) {
    const others = outer.items.filter(i => i !== item), step = Math.max(1, Math.floor(others.length / 8)), some = others.filter((_, i) => i % step === 0).slice(0, 8);
    const inner = g.items.map(i => i[0]), n = inner.length, thin = !rich(g), share = sum(g.items) / Math.max(1, sum([item]));
    if (tag(inner[0]) === 'p' && !g.marked) return true;
    if (thin && !g.marked && outer.marked && (n < 5 || share < 0.8)) return true;        // a few links in something that says it is an item
    if (!thin && g.leader && outer.leader && alike(g.leader, outer.leader) >= ALIKE) return false;      // answers to a comment
    // A few parts in one of many: what a card is made of, unless the many are rows with cards in them, or parts of a page.
    const inRows = beside(inner[0], inner[1] || inner[0]) && share > 0.95 && !beside(outer.items[0][0], outer.items[1][0]);
    if (!g.marked && n <= 6 && outer.items.length >= Math.max(8, 2 * n) && !inRows && rich(outer) && (thin || !even(g))) return true;
    const twins = some.map(o => counterpart(item, g.p, o)), with_ = twins.filter(Boolean);
    if (n <= 12) {
      const rest = with_.map(w => g.marked ? (listed(w)?.items || []).map(i => i[0]) : elementsOf(w).filter(k => shown(k) && says(k))), even = rest.filter(r => r.length === n || r.length === split(g.p).of.size && !g.marked);
      const all = g.marked ? inner : elementsOf(g.p).filter(k => split(g.p).of.has(k));
      if (outer.items.length > 2 && even.length >= 0.7 * some.length && all.length > 1) {
        let across = 0, within = 0, a = 0, w = 0;
        for (const r of even) for (const e of inner) { const i = all.indexOf(e); if (r[i]) { across += fits(e, r[i]); a++; } }
        for (const e of inner) for (const f of inner) if (e !== f) { within += fits(e, f); w++; }
        if (a && w && across / a - within / w > 0.08) return true;
        if (thin && outer.items.length >= 3 && beside(inner[0], inner[1]) && !beside(outer.items[0][0], outer.items[1][0])) return true;
      }
      // The same words in each of them: Details, Buy, 12 reviews.
      const said = some.map(o => new Set(o.flatMap(e => leaves(e).map(same))));
      const often = inner.filter(e => { const s = same(raw(e)); return s && s.length <= 40 && said.filter(x => x.has(s)).length >= some.length / 2; }).length;
      if (often >= n / 3) return true;
    }
    // Two halves of one card of many; but not two cards in each of many rows.
    if (n === 2 && !g.marked && outer.items.length > 3 && with_.length >= some.length / 2 && !inRows) return true;
    if (share >= 0.5 || !(thin || n === 2) || with_.length < some.length / 3) return false;
    // What is hidden in it does not count: asked only now, as it is slow.
    const seen = list => list.reduce((n, e) => n + words(prop(e, 'innerText') || '').length, 0);
    return seen(inner) < 0.5 * seen(item);
  }

  /** Whether its items are one like the other, and not the picture, the words and the price of one thing. */
  const even = g => { const k = g.items.slice(0, 4).map(i => i[0]); let n = 0, s = 0; for (const a of k) for (const b of k) if (a !== b) { s += fits(a, b); n++; } return n > 0 && s / n >= 0.75; };

  /** Parts of a page, each with a list of its own in it, are not what is asked for. */
  function areSections(g) {
    const some = g.items.slice(0, 6);
    if (g.marked || g.items.length >= 30) return false;
    const all = g.items.length < 6 ? g.items.map(i => sum([i])) : [], most = Math.max(0, ...all);      // head, body and foot of a page
    if (most > 1000 && most > 0.9 * all.reduce((a, b) => a + b, 0)) return true;
    if (some.filter(i => queryAll(i[0], 'h1, h2, h3, h4, [role=heading]').slice(0, 30).filter(h => shown(h)).length > 3).length > some.length / 2) return true;
    return some.filter(i => i.length === 1 && (function holds(e, depth) {
      const all = sizeOf(e);
      if (split(e).groups.some(o => o.items.length > 2 && sum(o.items) >= 0.5 * all && rich(o) && alike(o.leader, g.leader) < ALIKE && even(o))) return true;
      const k = depth < 6 && elementsOf(e).find(x => sizeOf(x) >= 0.6 * all); return !!k && holds(k, depth + 1);
    })(i[0], 0)).length > some.length / 2;
  }

  /** Goes up from an element to the nearest level whose siblings are alike, and further while that was only a part of something that repeats. */
  function climb(from, best) {
    for (let x = from; x && x !== document.documentElement; x = up(x)) {
      if (isData(x)) { if (!best || has(x, 'role') || !(rich(best) && best.items.length > 4)) return { table: x, list: x }; continue; }
      const p = up(x); if (!p) break;
      if (tag(x) === 'tr') { const t = closest(x, 'table'); if (t && isData(t)) continue; }
      let g = split(p).of.get(x);
      if (ITEMS_ALL.has(roleOf(x))) { let c = p; while (c && !listRole(c)) c = up(c); const l = c && listed(c); if (l && l.items.some(i => i[0] === x)) g = l; }
      if (!g || g.items.length < 2 || best && g.p === best.p) continue;
      const item = g.items.find(i => i.includes(x));
      if (best && !onlyParts(best, g, item) || areSections(g)) continue;
      best = g;
    }
    return best;
  }
  const ITEMS_ALL = new Set(Object.values(ITEMS).flat());

  /** Cards in rows of three: the rows are only there to put them in place. */
  function joined(g) {
    if (!g || g.marked || g.table || g.items.length < 2 && !g.items[0] || split(g.p).turns) return g;
    const above = up(g.p), o = above && split(above), outer = o && o.of.get(g.p);
    if (!outer || o.turns || outer.items.length < 2 || !rich(g) || g.items.length > 12) return g;
    const full = i => { const s = split(i[0]), k = elementsOf(i[0]).filter(e => shown(e) && says(e)); return k.length > 0 && k.every(e => alike(printOf(e), g.leader) >= ALIKE) && (s.of.size === 0 || s.groups.length === 1); };
    if (beside(outer.items[0][0], outer.items[1][0]) || g.items.length > 1 && !beside(g.items[0][0], g.items[1][0]) || !outer.items.every(full)) return g;
    return { items: outer.items.flatMap(i => elementsOf(i[0]).filter(e => shown(e) && says(e)).map(e => [e])), p: above, leader: g.leader, deep: true };
  }

  /** What is in an element that was pointed at as a whole: the list in a frame around it. */
  function within(e) {
    for (let c = e, depth = 0; c && depth < 12; depth++) {
      if (isData(c)) return { table: c, list: c };
      const l = listed(c); if (l) return l;
      const all = Math.max(1, sizeOf(c)), groups = split(c).groups.map(g => ({ g, n: sum(g.items) })).sort((a, b) => b.n - a.n), top = groups[0];
      // One of three that has all the words is the middle of a page.
      if (top && top.g.items.length > (rich(top.g) ? 1 : 2) && top.n >= 0.5 * all && !(top.g.items.length < 6 && top.g.items.some(i => sum([i]) > 0.8 * top.n)) && !areSections(top.g)) return top.g;
      if (top && top.n >= 0.5 * all) { const j = joined(split(top.g.items[0][0]).groups.sort((a, b) => b.items.length - a.items.length)[0]); if (j?.deep) return j; }
      c = elementsOf(c).find(k => sizeOf(k) >= 0.6 * all && shown(k));
    }
    return null;
  }

  function find(e) {
    const was = kept.get(e);
    if (was) { const again = resume(e, was); if (again) return again; }
    if (isData(e)) return { table: e, list: e };
    const own = listed(e); if (own) return own;
    if (ITEMS_ALL.has(roleOf(e)) || roleOf(e) === 'row' || CELL.test(roleOf(e))) {      // it says itself what it is one of
      for (let c = up(e); c; c = up(c)) { if (isData(c)) return { table: c, list: c }; const l = listRole(c) && listed(c); if (l) { if (l.items.some(i => i[0] === e)) return l; break; } if (listRole(c)) break; }
    }
    let inner = within(e);
    if (inner?.table || inner?.marked && inner.p !== e && inner.items.length > 1 && sizeOf(inner.p) >= 0.9 * sizeOf(e) && !split(up(e) || e).of.get(e)) return inner;
    if (inner?.marked && inner.items.length < 2) inner = null;
    const around = up(e) && split(up(e)).of.get(e);
    // A comment with its answers in it is one of the comments, and not the list of the answers.
    if (inner && around?.items.length > 1 && inner.leader && alike(inner.leader, printOf(e)) >= ALIKE) inner = null;
    const g = inner ? climb(inner.p, inner) : climb(e, null);
    if (!g || g.table) return g;
    if (g.items.length < 2 || !g.marked && g.items.length === 2 && !rich(g)) return null;
    return joined(g);
  }

  function resume(e, was) {
    if (was.table) return isTable(e) ? { table: e, list: e } : null;
    if (was.marked) return listed(e);
    const p = was.p && prop(was.p, 'isConnected') ? was.p : e, of = q => split(q).groups.map(g => ({ g, n: alike(g.leader, was.leader) * 1e6 + g.items.length })).sort((a, b) => b.n - a.n)[0]?.g;
    if (was.deep) { const g = split(p).groups.map(o => o.items.flatMap(i => elementsOf(i[0]).filter(k => shown(k) && says(k) && alike(printOf(k), was.leader) >= ALIKE).map(k => [k]))).sort((a, b) => b.length - a.length)[0]; return g?.length ? { items: g, p, leader: was.leader, deep: true } : null; }
    const g = of(p);
    if (g && alike(g.leader, was.leader) >= ALIKE) return g;
    const one = elementsOf(p).filter(k => shown(k) && says(k) && alike(printOf(k), was.leader) >= ALIKE);      // a last page with one thing on it
    return one.length ? { items: one.map(k => [k]), p, leader: was.leader } : null;
  }

  // ------------------------------------------------------------------ whether there are more

  const NUMBER = "(\\d{1,3}(?:[.,'’\\s]\\d{3})+|\\d+)", value = s => +s.replace(/\D/g, '');
  const SPAN = new RegExp(`(?<![\\d.,/-])${NUMBER}\\s?(?:[-–—~]|\\p{L}{1,3})\\s?${NUMBER}\\s*(?:/|\\p{L}{1,10})\\s*${NUMBER}(?![\\d%:/+]|\\s?\\+|[.,-]\\d)`, 'u');
  const PART = new RegExp(`(?<![\\d.,/-])${NUMBER}\\s*(?:/|\\p{L}{1,4})\\s*${NUMBER}(?![\\d%:/+]|\\s?\\+|[.,-]\\d)`, 'u');
  const COUNT = new RegExp(`^[^\\d]{0,24}?${NUMBER}\\s*(?:results?|items?|products?|entries|records|rows|matches|hits|listings|résultats?|produits?|articles?|ergebnisse|treffer|artikel|produkte|einträge|resultados|artículos|productos|produtos|risultati|prodotti|articoli|resultaten|producten|resultater|varer|träffar|tulosta|wyników|результат\\p{L}*|товар\\p{L}*|件|条|個|个|건|개)(?!\\p{L})`, 'iu');
  const ABOUT = /[~≈<>≥]|\b(over|about|around|more than|up to|top|first|last|per|plus de|environ|über|etwa|rund|ca|circa|más de|cerca|mais de|oltre|ruim|около|более)\b|约|約|超/i;

  /** What lies around a list, the nearest first: [element, is it after the list]. Not its rows. */
  function* around(list, rows, levels) {
    const mine = new Set(rows);
    for (let p = list, was = null, n = 0; p && n <= levels; was = p, p = up(p), n++) {
      const all = elementsOf(p), at = was ? all.indexOf(was) : -1, near = [];
      if (!was) { const inner = []; (function walk(x, depth) { for (const k of elementsOf(x)) { if (mine.has(k)) continue; if (depth < 3 && rows[0] && inside(k, rows[0])) walk(k, depth + 1); else inner.push([k, true]); } })(p, 0); if (inner.length <= 50) yield inner; continue; }
      if (rows[0] && mine.has(was)) continue;
      all.forEach((k, i) => { if (i !== at && !NOTHING.test(tag(k))) near.push([k, i > at]); });
      yield near.sort((a, b) => b[1] - a[1]);
      if (p === document.body) return;
    }
  }

  /** How many the page says there are, when it says it near the list and only once. */
  function claimed(list, rows, found) {
    for (const exact of [true, false]) for (const level of around(list, rows, 6)) {
      const said = new Set();
      for (const [s] of level) {
        const size = raw(s).length; if (!/\d/.test(raw(s)) || size > 3000) continue;
        (function look(e, depth) {
          const all = words(raw(e));
          if (!/\d/.test(all) || !visible(e, { visibilityProperty: true })) return;
          if (all.length <= 110) {
            const t = read([e], ' '), a = SPAN.exec(t), b = !exact && PART.exec(t), c = !exact && !a && COUNT.exec(t);
            if (a) { const [x, y, z] = a.slice(1).map(value), n = y - x + 1; if (x <= y && y <= z && !(z > 1900 && z < 2100 && !/^\s*\p{L}{3}/u.test(t.slice(a.index + a[0].length))) && n >= found / 2 && n <= found * 2 && !ABOUT.test(t)) { said.add(z); return; } }
            if (b) { const [x, z] = b.slice(1).map(value); if (x === found && z > x) { said.add(z); return; } }
            if (c && value(c[1]) >= found && !ABOUT.test(t) && (t.match(/\d[\d.,'’]*/g) || []).length === 1) { said.add(value(c[1])); return; }
          }
          if (depth < 8) for (const k of elementsOf(e)) look(k, depth + 1);
        })(s, 0);
      }
      if (said.size) return said.size === 1 ? [...said][0] : undefined;
    }
  }

  // Only when neither the link itself nor the numbers beside it tell.
  const NEXT = /^((go to )?(the )?next( page)?|older|older posts|suivante?|page suivante|weiter|nächste|nächste seite|siguiente|página siguiente|próxim[ao]|próxima página|seguinte|successiv[ao]|pagina successiva|avanti|volgende|volgende pagina|nästa|neste|næste|seuraava|następna|dalej|další|sonraki|επόμενη|далее|следующая|вперед|наступна|次へ|次|次のページ|下一页|下一頁|下页|다음|التالي|الصفحة التالية|הבא|अगला)$/i;
  const MORE = /^((show|load|view|see) )?(\d+ )?more( results| items| products| posts| comments| stories)?$|^(mehr (anzeigen|laden)|mehr|weitere (anzeigen|laden)|(voir|afficher|charger) (plus|la suite)|(ver|mostrar|cargar|carregar) (más|mais)|(mostra|carica) (altro|altri)|(meer|toon meer)( laden| tonen)?|(visa|ladda|last inn|vis|indlæs) (fler|flere|mer)|(pokaż|załaduj) więcej|daha fazla( göster| yükle)?|(показать|загрузить) (ещё|еще|больше)|もっと見る|さらに表示|(加载|查看|显示)更多|更多|더 ?보기|عرض المزيد|המשך)$/i;
  const ARROW = /^[›»→>❯▶⟩❱➔➜]+$/, BACK = /^[‹«←<❮◀⟨❰]+$|^(prev|previous|zurück|précédente?|anterior|vorige|précédent|назад|前へ|上一页)$/i;
  const labelOf = e => clean(nameOf(e, roleOf(e) || 'button')), bareLabel = s => words(s.replace(/[›»→>❯▶⟩❱➔➜…]|\.\.\./g, ' '));
  const isWord = (list, e, said = [labelOf(e), clean(raw(e))]) => said.some(s => s.length < 40 && (list.test(bareLabel(s)) || list.test(bareLabel(s).replace(/\s*:?\s*\d[\d.,]*(\s*(\/|\p{L}{1,4})\s*\d[\d.,]*)?$/u, ''))));
  const isOff = e => is(e, ':disabled') || attr(e, 'aria-disabled') === 'true' || !!closest(e, '[aria-disabled=true], li.disabled');

  /** Whether a link leads to the same page with another number in its address: 2 when it does, 1 when only what is asked for differs, 0 when it goes elsewhere. */
  function step(e) {
    if (tag(e) !== 'a' || !has(e, 'href')) return 1;
    if (/^\s*(#|javascript:)/i.test(attr(e, 'href')) || !attr(e, 'href')) return 1;
    let to, at; try { to = new URL(hrefOf(e)); at = new URL(document.URL); } catch { return 0; }
    if (to.origin !== at.origin) return 0;
    const ends = s => s.replace(/\/+$/, ''), a = ends(at.pathname), b = ends(to.pathname);
    if (a !== b) {
      const number = s => s.replace(/(^|[\/._-]|page|p|seite|pagina|sida|strona)\d+(?=$|[\/._-])/gi, '$1#');
      if (number(a) === number(b)) return 2;
      const rest = s => s.replace(/\/?(index|page|p|seite|pagina|sida|strona)?[\/._-]?\d*(\.\w+)?$/i, '');
      return rest(a) === rest(b) && /\d/.test(b.slice(rest(b).length)) ? 2 : 0;
    }
    // By hand: Firefox does not let a world of its own go through searchParams.
    const asked = u => new Map(u.search.slice(1).split('&').filter(Boolean).map(s => { const i = s.indexOf('='); return i < 0 ? [s, ''] : [s.slice(0, i), s.slice(i + 1).replace(/\+/g, '%20')]; })), p = asked(to), q = asked(at);
    let numbers = 0, others = 0;       // how many on a page is no place in the list, and neither is the start
    for (const k of new Set([...p.keys(), ...q.keys()])) { const x = p.get(k) ?? null, y = q.get(k) ?? null; if (x !== y) { if (/size|limit|count|show|per|rows|view/i.test(k) || x === '0' && y === null) continue; if (/^(after|cursor|token|start|from|offset|page|p)$/i.test(k) && x) numbers++; else if (/^\d+$/.test(x || '') && (y === null || /^\d+$/.test(y))) numbers++; else others++; } }
    return numbers && !others ? 2 : numbers || others ? 1 : 0;
  }

  const elsewhere = a => { try { const to = new URL(hrefOf(a)); return to.origin === new URL(document.URL).origin && /\d/.test(to.pathname + to.search); } catch { return false; } };

  /** What brings the next ones: {ref}, or {end} when it is there and off. */
  function nextOf(list, rows) {
    const size = Math.min(sizeOf(list), sum(rows.map(r => [r]))), line = rows.length > 2 && Math.abs(boxOf(rows[0]).y0 - boxOf(rows.at(-1)).y0) < 2;
    // Another list with a pager of its own is not ours to turn.
    const foreign = (c, top) => { for (let a = c; a && a !== top; a = up(a)) for (const b of elementsOf(up(a))) { if (b === a || inside(b, c)) continue; if (sizeOf(b) >= 0.5 * size && sizeOf(b) > 20) return true; } for (let a = c; a && a !== top; a = up(a)) for (const g of split(up(a)).groups) if (!g.items.some(i => i.includes(a)) && g.items.length > 2 && sum(g.items) >= 0.5 * size && letters(raw(g.items[0][0])).length > 4) return true; return false; };
    for (const level of around(list, rows, 12)) {
      const found = [];
      for (const [s, after] of level) {
        const all = (is(s, 'a, button') ? [s] : []).concat(queryAll(s, 'a, button, [role=button], [role=link], input[type=submit], input[type=button]'));
        if (!all.length || all.length > 400) continue;
        for (const c of all) {
          const rel = /(^|\s)next(\s|$)/i.test(attr(c, 'rel') || ''), own = raw(c).length > 300 ? '-' : clean(raw(c));
          if (!rel && own.length > 40) continue;
          const label = own && !has(c, 'aria-label') && !has(c, 'aria-labelledby') ? own : labelOf(c), said = [label, own];       // its name is slow to find, and is mostly its words
          const word = isWord(NEXT, c, said), more = isWord(MORE, c, said), arrow = ARROW.test(own);
          if (!(rel || word || more || arrow) || !shown(c) && !rel || !visible(c, { visibilityProperty: true })) continue;
          // The numbers beside it.
          let box = up(c), numbers = 0; for (let n = 0; box && n < 4 && raw(box).length < 400; n++, box = up(box)) { numbers = leaves(box).filter(x => /^\d{1,5}$/.test(x)).length; if (numbers > 1) break; }
          let sheets = false; for (let x = up(c), n = 0; x && n < 3 && words(raw(x)).length < 80; x = up(x), n++) sheets ||= /\d\s+\D{1,8}\s\d/.test(words(raw(x)));      // Page 1 of 50
          const at = step(c) || ((word || rel) && sheets && elsewhere(c) ? 2 : 0), pager = numbers > 1, leads = tag(c) === 'a' && has(c, 'href');
          if (!at) continue;
          if (line && !pager && at < 2) continue;                  // it moves a row of pictures on
          if (arrow && !word && !pager && at < 2) continue;
          if (more && !word && (!after || leads && at < 2 && !rel && !/^\s*(#|javascript:)/i.test(attr(c, 'href')))) continue;
          if (foreign(c, s)) continue;
          found.push({ c, after, rank: (rel ? 8 : 0) + (word ? 6 : 0) + (at === 2 ? 2 : 0) + (pager ? 2 : 0) + (more ? 3 : 0) + (arrow ? 1 : 0) + (after ? 1 : 0), off: isOff(c), arrow: arrow && !word && own });
        }
        if (!found.length) { const c = byNumber(s, foreign); if (c) found.push({ c, rank: 1, off: false }); }
      }
      if (!found.length) continue;
      found.sort((a, b) => b.rank - a.rank);
      const on = found.find(f => !f.off && f.rank >= found[0].rank - 1);
      return on ? { ref: refOf(on.c) } : { end: refOf(found[0].c) };
    }
    return null;
  }

  /** Only numbers: the one after that which is no link. */
  function byNumber(s, foreign) {
    if (raw(s).length > 600) return null;
    const all = [];
    (function walk(e) { const t = words(raw(e)); if (/^\d{1,5}$/.test(t) && elementsOf(e).length < 2 && shown(e)) { const c = is(e, 'a, button') ? e : query(e, 'a, button') || e; all.push({ e: c, n: +t, now: has(e, 'aria-current') || has(c, 'aria-current') || attr(c, 'aria-pressed') === 'true' || !is(c, 'a[href], button') }); } else for (const k of elementsOf(e)) walk(k); })(s);
    const now = all.filter(x => x.now), to = now.length === 1 && all.length > 1 && all.find(x => x.n === now[0].n + 1 && !x.now);
    return to && step(to.e) && !isOff(to.e) && (step(to.e) === 2 || all.length > 2) && !foreign(to.e, s) ? to.e : null;
  }

  /** Whether scrolling brings more: it is not at its end, and it looks as if more were to come. */
  function scrolls(list, rows, total) {
    let box = null; for (let p = list; p && p !== document.body && p !== document.documentElement; p = up(p)) if (/auto|scroll/.test(styleOf(p).overflowY) && prop(p, 'scrollHeight') > prop(p, 'clientHeight') + 4 && prop(p, 'clientHeight') > 40) { box = p; break; }
    const page = document.scrollingElement || document.documentElement, by = box || page, left = prop(by, 'scrollHeight') - prop(by, 'clientHeight') - prop(by, 'scrollTop');
    if (!rows.length) return false;
    const last = Math.max(...[rows[0], ...rows.slice(-5)].map(r => boxOf(r).y1)), high = (boxOf(rows.at(-1)).y1 - boxOf(rows.at(-1)).y0) || 20;
    if (total > rows.length && left > 4 && (+attr(list, 'aria-rowcount') > 0 || has(rows[0], 'aria-setsize'))) return true;
    if (attr(list, 'role') === 'feed' && !(total <= rows.length)) return true;
    // Room is kept under the last one for those that are not drawn yet.
    if (left > 4) for (let p = list, n = 0; p && n < 5 && p !== document.body; p = up(p), n++) {
      const end = p === box ? boxOf(p).y0 - prop(p, 'scrollTop') + prop(p, 'scrollHeight') : boxOf(p).y1, room = end - last;
      if (room > Math.max(100, 2 * high)) { const below = elementsOf(p).some(k => !inside(k, rows[0]) && !rows.includes(k) && boxOf(k).y0 >= last - 2 && /\S/.test(raw(k))); if (below) break; if ((p === box || styleOf(p).position === 'relative' || /px/.test(prop(p, 'style')?.height + prop(p, 'style')?.paddingBottom) || elementsOf(p).some(k => !rows.includes(k) && boxOf(k).y0 >= last - 2))) return true; }
      if (p === box) break;
    }
    // Something that turns, right behind the last one.
    for (const level of around(list, rows, 3)) for (const [s, after] of level) {
      if (!after || sizeOf(s) > 40) continue;
      if ([s, ...queryAll(s, '*').slice(0, 30)].some(k => visible(k, { visibilityProperty: true, opacityProperty: true }) && (roleOf(k) === 'progressbar' || attr(k, 'aria-busy') === 'true' || styleOf(k).animationName !== 'none' && styleOf(k).animationIterationCount === 'infinite'))) return true;
    }
    return false;
  }

  // ------------------------------------------------------------------ the same list in another document

  const SETS = ['classes', 'tags', 'inner'], flat = q => q && { ...q, ...Object.fromEntries(SETS.map(s => [s, [...q[s]]])) }, whole = q => q && { ...q, ...Object.fromEntries(SETS.map(s => [s, new Set(q[s])])) };
  /** Whether what was found is made as the list was that is looked for. Without rows nothing speaks against it. */
  const madeAs = (g, was) => !!g.table === was.table && (!g.leader || !was.leader || alike(g.leader, was.leader) >= ALIKE);

  // ------------------------------------------------------------------ the answer

  /**
   * Null when it is one of nothing. Otherwise found: all rows that are there now; rows: those from `from` on, at most `limit`; more: 'scroll' or 'next', and then
   * next: the ref of what to press; missing: columns that were asked for and are not there; off: the ref of what would bring more and is switched off.
   * follow: gives made, what the list is made of, and where in it each row stands. made: from another document, and then only a list that is made so is one.
   */
  return (e, { columns: want, from = 0, limit = 50, links = false, follow = false, made } = {}) => {
    split_ = new WeakMap(); print_ = new WeakMap(); bare.clear();
    const was = made && { ...made, leader: whole(made.leader) };
    if (was && !kept.has(e)) kept.set(e, was);
    const g = find(e);
    if (!g || was && !madeAs(g, was)) return null;
    let list = g.list || g.p, t = null;
    if (/^(tbody|thead|tfoot)$/.test(tag(list))) list = parent(list);
    kept.set(list, { table: !!g.table, marked: g.marked, p: g.p, leader: g.leader, deep: g.deep });
    if (g.table) { t = readTable(list, want); if (was?.columns && t.columns && was.columns.join('|') !== t.columns.join('|')) return null; }
    else inOrder(g.items, i => i[0], 'aria-posinset');
    const items = t ? t.items : g.items, rows = items.flat(), found = items.length;
    let total;
    if (t) {
      const said = +attr(list, 'aria-rowcount');
      // The headings are counted with the rows, when the page does as it should.
      if (said > 0) total = t.heads.length && (t.heads.some(r => has(r.e, 'aria-rowindex')) || said === found + t.heads.length) ? said - t.heads.length : said;
    } else if (rows.length) { const said = +(attr(rows[0], 'aria-setsize') || attr(list, 'aria-setsize')); if (said > 0) total = said; }
    if (total === undefined && found) total = claimed(list, rows, found);
    if (total < found) total = undefined;
    const next = found ? nextOf(list, rows) : null; if (next?.ref && total === found) total = undefined;
    const more = next?.ref ? 'next' : !next && found && !(total === found) && scrolls(list, rows, total) ? 'scroll' : undefined;
    const out = { list: refOf(list), role: roleOf(list) || 'group', rows: [], found };
    if (t?.columns) out.columns = t.columns;
    const missing = t ? t.missing : want || []; if (missing.length) out.missing = missing;
    if (total !== undefined) out.total = total;
    if (more) out.more = more;
    if (next?.ref) out.next = next.ref;
    if (next?.end) out.off = next.end;
    if (follow) out.made = { table: !!g.table, marked: g.marked, deep: g.deep, leader: flat(g.leader), columns: t?.columns };
    for (let i = Math.max(0, from); i < Math.min(found, from + limit); i++) {
      const row = { ref: refOf(items[i][0]), cells: t ? t.cells(i) : [plain(read(items[i], ' | ') || clean(signs(items[i][0])))] };
      const to = links && linkOf(items[i]); if (to) row.address = to;
      if (follow) row.at = Math.round(boxOf(items[i][0]).y0 - boxOf(list).y0);
      out.rows.push(row);
    }
    return out;
  };
}
