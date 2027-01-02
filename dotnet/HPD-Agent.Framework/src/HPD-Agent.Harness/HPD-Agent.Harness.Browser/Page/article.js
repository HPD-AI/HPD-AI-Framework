// The text of a page for reading: an article, a mail, a manual, a thread, without what stands around it.
// A function of the kit of page.js, in the same world. It changes nothing in the page, and the same page gives the same text.
(kit) => {
  const { T, tag, attr, has, is, prop, kids, kind, parent, childrenOf, words, letters, plain, boxOf, valueOf, refOf } = kit;
  const doc = name => Object.getOwnPropertyDescriptor(Document.prototype, name).get.call(document);      // a picture called "body" would be document.body
  const NEVER = /^(script|style|template|noscript|head|link|meta|title|desc|metadata|defs|symbol|clipPath|mask|marker|source|track|param|datalist|rp|iframe|frame|object|embed|canvas|video|audio|progress|meter|annotation|annotation-xml)$/;
  const NAV = new Set(['navigation', 'menu', 'menubar', 'toolbar', 'tablist', 'search', 'banner', 'contentinfo']);
  const OPEN = '\uE001', SHUT = '\uE002';                // around words that are struck out, until a line is whole; the page's own letters of that kind are icons and go
  const solid = s => s.replace(/[\u200B\u2060\uFEFF\u00AD\uE000-\uF8FF]/g, '');
  const wide = /[\u0E00-\u0EFF\u1000-\u109F\u1780-\u17FF\u2E80-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF]/g;
  const size = s => s.replace(/\s+/g, '').length + (s.match(wide)?.length || 0);       // how much is said: a sign of Chinese says more than a letter

  // ------------------------------------------------------------------ what a person can see, as a tree of blocks, runs of words and kinds

  const formula = m => {
    const tex = [...Element.prototype.querySelectorAll.call(m, 'annotation')].find(a => /tex/i.test(attr(a, 'encoding') || ''));
    const own = n => {
      if (kind(n) === 3) return words(n.data);
      const t = tag(n) || '', all = [...kit.nodesOf(n)].filter(k => kind(k) === 1 || kind(k) === 3 && /\S/.test(k.data)).map(own), low = s => s.length > 1 ? `{${s}}` : s;
      if (/^annotation/.test(t)) return '';
      if (/^(msup|mover|msub|munder)$/.test(t)) return all[0] + (/^ms?up|mover/.test(t) ? '^' : '_') + low(all[1] || '');
      if (/^(msubsup|munderover)$/.test(t)) return `${all[0]}_${low(all[1] || '')}^${low(all[2] || '')}`;
      return t === 'mfrac' ? `${low(all[0] || '')}/${low(all[1] || '')}` : t === 'msqrt' ? `√{${all.join('')}}` : t === 'mtr' ? all.join(' ') + '; ' : all.join('');
    };
    return bare(words(attr(m, 'alttext') || (tex ? tex.textContent : own(m))));
  };
  const bare = s => /^\{\\(?:display|text)style ([^]*)\}$/.exec(s)?.[1].trim() ?? s;

  const drawn = (e, part) => {         // the words that a style puts before or after
    const look = getComputedStyle(e, part), c = look.content;
    if (!c || c[0] !== '"' || c.includes('counter') || look.visibility !== 'visible' || look.display === 'none' || +look.opacity < 0.05 || parseFloat(look.fontSize) === 0) return '';
    const s = solid((/^"((?:[^"\\]|\\.)*)"/.exec(c)?.[1] || '').replace(/\\(?:([0-9a-f]{1,6})\s?|(.))/gi, (_, n, c) => c ?? (+`0x${n}` <= 0x10FFFF ? String.fromCodePoint(+`0x${n}`) : ''))).replace(/\s+/g, ' ');
    if (s.trim().length < 3 && look.fontFamily !== getComputedStyle(e).fontFamily) return '';          // a letter of a font of icons
    return /^(inline|contents)$/.test(look.display) || !s.trim() ? s : ` ${s} `;
  };

  /** What a page lets come into sight when one scrolls to it: in its place, out of sight now, and made to move. */
  const comes = (e, look) => {
    if (!/^(static|relative)$/.test(look.position) || look.pointerEvents === 'none' || !(look.transform !== 'none' || look.willChange !== 'auto' || look.animationName !== 'none' || /opacity|all/.test(look.transitionProperty) && /[1-9]/.test(look.transitionDuration))) return false;
    const b = boxOf(e);
    return b.x1 > b.x0 && b.y1 > b.y0 && (b.y0 >= innerHeight || b.y1 <= 0);
  };

  const text = (s, from) => ({ text: from.struck && /\S/.test(s) ? OPEN + s + SHUT : s, u: size(s) });

  const roman = n => { let out = ''; for (const [v, s] of [[1000, 'm'], [900, 'cm'], [500, 'd'], [400, 'cd'], [100, 'c'], [90, 'xc'], [50, 'l'], [40, 'xl'], [10, 'x'], [9, 'ix'], [5, 'v'], [4, 'iv'], [1, 'i']]) while (n >= v) { out += s; n -= v; } return out; };
  const alpha = n => { let out = ''; for (; n > 0; n = Math.floor((n - 1) / 26)) out = String.fromCharCode(97 + (n - 1) % 26) + out; return out; };
  function markOf(e, look, ends) {     // the number of an item as the list shows it, or a dash
    const list = parent(e);
    if (!list || tag(list) !== 'ol' || tag(e) !== 'li') return '- ';
    let all = ends.get(list);
    if (!all) {
      ends.set(list, all = new Map());
      const items = [...childrenOf(list)].filter(c => tag(c) === 'li'), step = has(list, 'reversed') ? -1 : 1;
      let n = has(list, 'start') ? list.start : step < 0 ? items.length : 1;
      for (const i of items) { if (has(i, 'value')) n = i.value; all.set(i, n); n += step; }
    }
    const n = all.get(e), type = look.listStyleType;
    if (type === 'none') return /counter/.test(getComputedStyle(e, '::before').content) ? `${n}. ` : '- ';
    const s = n > 0 && n < 4000 && /-roman$/.test(type) ? roman(n) : n > 0 && /-(alpha|latin)$/.test(type) ? alpha(n) : String(n);
    return (/^upper/.test(type) ? s.toUpperCase() : s) + '. ';
  }

  /**
   * One element, or null when it shows nothing. from: what holds for what is in it.
   * cut, cutAbs: in a box that lets nothing of it be seen, and the same for what has its place from further out. away: where nobody can scroll to.
   */
  function walk(e, from, know) {
    const t = tag(e);
    if (NEVER.test(t)) return null;
    if (t === 'br') return from.shown ? { text: '\n', u: 0 } : null;
    const look = getComputedStyle(e), display = look.display;
    if (display === 'none' || look.contentVisibility === 'hidden' || +look.opacity < 0.05 && !comes(e, look)) return null;
    const role = (attr(e, 'role') || '').trim().toLowerCase().split(/\s+/)[0], root = e === know.top || e === know.body;
    const inLine = /^(inline|contents|ruby|math)/.test(display) || from.svg, box = display === 'inline' || display === 'contents' || from.svg ? null : boxOf(e);
    const moved = box ? look.transform : 'none', fixed = !!box && !root && look.position === 'fixed', placed = !!box && (look.position !== 'static' || moved !== 'none');
    if (moved.startsWith('matrix(0, 0, 0, 0,')) return null;
    const space = look.whiteSpace, pre = /^(pre|break)/.test(space);

    let cut = fixed ? false : placed && look.position === 'absolute' ? from.cutAbs : from.cut, cutAbs = placed ? cut : from.cutAbs, away = from.away, loose = from.loose && !fixed, lost = from.lost;
    if (box && !root) {
      const w = box.x1 - box.x0, h = box.y1 - box.y0, closed = look.overflowX !== 'visible' || look.overflowY !== 'visible';
      if (closed && (w < 2 || h < 2)) { cut = true; cutAbs ||= placed; }
      const clip = look.position === 'absolute' || fixed ? /rect\((-?[\d.]+)px,? (-?[\d.]+)px,? (-?[\d.]+)px,? (-?[\d.]+)px\)/.exec(look.clip) : null;
      if ((clip && (clip[2] - clip[4] < 2 || clip[3] - clip[1] < 2)) || /^(inset\((5\d|[6-9]\d|100)(\.\d+)?%|circle\(0)/.test(look.clipPath)) cut = cutAbs = true;
      if (w > 0 && h > 0) {
        if (fixed) away = box.y1 <= 0 || box.x1 <= 0 || box.x0 >= innerWidth || box.y0 >= innerHeight;
        else if (!loose) away = from.fixed ? box.y1 <= 0 || box.x1 <= 0 : box.y1 <= know.top0 || (know.rtl ? box.x0 + scrollX >= innerWidth : box.x1 <= know.left0);
        else away = false;
        if (fixed && box.y0 < 0 && box.y1 >= innerHeight) loose = true;            // it holds the page, pushed up as `read` says
      }
      // What a box scrolls, or a track slides through it, can be brought into sight.
      if (closed && (/auto|scroll/.test(look.overflowX + look.overflowY)) && (prop(e, 'scrollWidth') > prop(e, 'clientWidth') || prop(e, 'scrollHeight') > prop(e, 'clientHeight'))) loose = true;
      if (from.closed && moved !== 'none') loose = true;
      from = { ...from, closed };
      lost = parseFloat(look.textIndent) < -500;           // words pushed out of their box, with a picture in their place
    }
    const fs = parseFloat(look.fontSize), shown = look.visibility === 'visible' && !cut && !away && fs > 0 && !lost;
    const node = { e, t, kids: [], block: !inLine, box, fs, u: 0 };
    know.nodes.set(e, node);
    const words1 = s => { if (shown && s) node.kids.push(text(s, { struck: false })); return node.kids.length ? node : null; };

    if (t === 'math') return words1(formula(e));
    if (t === 'img' || t === 'svg' || role === 'img' || (t === 'input' && e.type === 'image')) {
      const title = t === 'svg' && [...childrenOf(e)].find(c => tag(c) === 'title');
      const alt = words(attr(e, 'alt') || attr(e, 'aria-label') || (title ? title.textContent : ''));
      if (t !== 'svg' || alt) {
        if (!alt || !shown || /^\S+\.(jpe?g|png|gif|webp|svg|avif)$/i.test(alt) || attr(e, 'aria-hidden') === 'true' && !/^\{\\/.test(alt)) return null;
        if (/^\{\\/.test(alt)) return words1(bare(alt));
        if (letters(alt).length < 2 || /^:[^\s:]+:$/.test(alt)) return words1(alt);           // a smiley, or a painted first letter
        for (let p = parent(e), i = 0; p && i < 3; p = parent(p), i++) {                 // said beside it; of a face or an icon a part is enough
          const near = p.textContent, said = near.length < 400 ? letters(near) : '';
          if (said && (said.includes(letters(alt)) || box && box.x1 - box.x0 <= 48 && Math.abs(box.x1 - box.x0 - box.y1 + box.y0) < 4 && alt.split(/\s+/).some(w => letters(w).length > 2 && said.includes(letters(w))))) return null;
        }
        node.image = solid(alt).replace(/\[/g, '(').replace(/]/g, ')');
        return node;
      }
    }
    if (/^(input|textarea|select)$/.test(t)) {
      if (is(e, 'li input[type=checkbox]')) return shown ? { text: e.checked ? '[x] ' : '[ ] ', u: 0 } : null;
      const value = is(e, 'input[type=checkbox], input[type=radio], input[type=hidden], input[type=range], input[type=color]') ? '' : is(e, 'input[type=submit], input[type=reset], input[type=button]') ? e.value : valueOf(e, 'textbox');
      if (!value || !shown) return null;
      node.button = node.drop = t !== 'textarea'; node.kept = t === 'textarea';
      node.kids.push(t === 'textarea' ? { text: solid(value), u: size(value) } : text(' ' + solid(value).replace(/\s+/g, ' ') + ' ', from));
      return node;
    }

    if (/^h[1-6]$/.test(t) && (!role || role === 'heading') || role === 'heading') { node.is = 'h'; node.level = +attr(e, 'aria-level') || +t[1] || 2; }
    else if ((t === 'li' && !/^(none|presentation)$/.test(role)) || role === 'listitem') { node.is = 'li'; node.mark = markOf(e, look, know.ends); node.unmarked = look.listStyleType === 'none'; }
    else if (t === 'tr' || role === 'row') node.is = 'row';
    else if (/^t[dh]$/.test(t) || /^(cell|gridcell|columnheader|rowheader)$/.test(role)) { node.is = 'cell'; node.head = t === 'th' || /header$/.test(role); node.across = t[0] === 't' && t.length === 2 ? prop(e, 'colSpan') : 1; node.down = t[0] === 't' && t.length === 2 ? prop(e, 'rowSpan') : 1; }
    else if (t === 'table' || /^(table|grid|treegrid)$/.test(role)) { node.is = 'table'; node.looks = /^(none|presentation)$/.test(role); }
    else if (t === 'blockquote') node.is = 'quote';
    else if ((t === 'pre' || t === 'code' && !inLine) && pre && !/line/.test(space) && !from.code) node.is = 'code';
    if (!node.block && /^(h|row|cell|table|quote|code)$/.test(node.is)) node.block = true;
    if (t === 'a' && has(e, 'href') || role === 'link') { node.link = true; const to = attr(e, 'href') || ''; node.local = to[0] === '#'; }
    if (t === 'button' || role === 'button') node.button = true;
    if (/^(main|article)$/.test(t) && !role || /^(main|article)$/.test(role)) node.place = role || t;
    if (t === 'nav' && !role || NAV.has(role) || /^(header|footer)$/.test(t) && !role && !from.section) node.nav = role || t;
    if (t === 'aside' && !role || role === 'complementary') node.aside = true;
    // What lies over the page. A box as large as the screen that says nothing of itself is how some apps are made.
    if (t === 'dialog' || /^(alert)?dialog$/.test(role) || attr(e, 'aria-modal') === 'true' || fixed && (box.x1 - box.x0) * (box.y1 - box.y0) < 0.8 * innerWidth * innerHeight) node.over = true;
    node.gap = box && !inLine ? 0 : (parseFloat(look.marginLeft) >= 3 ? 1 : 0) + (parseFloat(look.marginRight) >= 3 ? 2 : 0);
    if (box && inLine && parseFloat(look.paddingLeft) >= 3 && !/^(code|kbd|samp|mark)$/.test(t)) node.gap = 3;
    if (from.svg) node.gap = 3;

    const pass = { ...from, cut, cutAbs, away, loose, lost, shown, fixed: fixed || from.fixed, svg: from.svg || t === 'svg', code: from.code || node.is === 'code', struck: !from.code && node.is !== 'code' && (from.struck || /line-through/.test(look.textDecorationLine)),
      section: from.section || /^(article|main|section|aside|nav)$/.test(t) || /^(article|main|region|complementary)$/.test(role), head: from.head || node.is === 'h' || t === 'summary', depth: from.depth + 1 };
    if (pass.depth > 1200) return words1(words(e.textContent));           // deeper than a call can go
    const draws = shown && !pass.code && !pass.svg;
    if (draws) { const s = t === 'q' ? '"' : drawn(e, '::before'); if (s && !(node.is === 'li' && !letters(s))) node.kids.push(text(s, pass)); }
    const mute = [], drawnBeside = [];
    let said = false;
    const closed = t === 'details' && !has(e, 'open') ? [...childrenOf(e)].filter(c => tag(c) === 'summary').slice(0, 1) : null;
    for (const k of closed || kids(e)) {
      if (kind(k) === 3) {
        if (!shown) continue;
        const s = solid(k.data);
        if (pass.code) node.kids.push({ text: s.replace(/\r\n?/g, '\n'), u: size(s) });
        else if (s) { const one = text(pre ? s.replace(/[^\S\n]+/g, ' ') : s.replace(/\s+/g, ' '), pass); if (one.u) said = true; node.kids.push(one); }
      } else if (kind(k) === 1) {
        if (attr(k, 'aria-hidden') === 'true' && !from.code) { mute.push(k); node.kids.push({ mute: k }); continue; }
        // The numbers beside the lines of a program cannot be marked with the mouse, so that they are not copied with it.
        if (pass.code && (tag(k) === 'button' || /^\s*\d+\s*$/.test(k.textContent) && getComputedStyle(k).userSelect === 'none')) continue;
        let c;
        try { c = walk(k, pass, know); } catch { c = null; }               // one element that cannot be read is no reason to read none
        if (c) node.kids.push(c);
        else if (know.math) { const m = tag(k) === 'math' ? k : Element.prototype.querySelector.call(k, 'math'); if (m) { drawnBeside.push(k); node.kids.push({ lost: k, m }); } }
      }
    }
    // A formula that is drawn as a picture has its words beside it, where nobody sees them.
    if (drawnBeside.length) {
      const all = [...kids(e)].filter(k => kind(k) === 1), empty = n => n.text === undefined ? !n.image && (n.kids || []).every(empty) : !n.u;
      const picture = k => { if (!k || !(/^(svg|img)$/.test(tag(k)) || Element.prototype.querySelector.call(k, 'svg, img')) || know.nodes.has(k) && !empty(know.nodes.get(k))) return false; const b = boxOf(k); return b.x1 - b.x0 > 1 && b.y1 - b.y0 > 1; };
      const drawing = k => shown && (picture(all[all.indexOf(k) + 1]) || picture(all[all.indexOf(k) - 1]));
      node.kids = node.kids.map(k => !k.lost ? k : drawing(k.lost) ? text(formula(k.m), pass) : null).filter(Boolean);
    }
    if (mute.length) unmute(e, node, pass, know);
    if (draws) { const s = t === 'q' ? '"' : drawn(e, '::after'); if (s && !(node.is === 'li' && !letters(s))) node.kids.push(text(s, pass)); }

    // A button in a sentence or a heading is a part of what is said; any other is there to be pressed.
    if (said) for (const k of node.kids) if (k.button && !(k.t === 'input')) k.kept = true;
    if (node.button && t !== 'input' && !from.head) node.drop = true;
    if (!node.block && !from.svg && node.kids.some(k => k.block)) node.block = true;
    if (box && node.kids.length === 1 && node.kids[0].text?.trim().length <= 2 && look.float !== 'none') { node.block = false; node.gap = 0; }          // a large first letter
    if (node.is === 'h' || node.is === 'cell' || node.kids.length) return node;
    know.nodes.delete(e);
    return null;
  }

  /**
   * What is taken out for those who listen is mostly there for those who look: a price, or the whole page while a dialog is open. It is read, once:
   * where its words stand beside it too, out of sight, those are the better ones.
   */
  function unmute(e, node, pass, know) {
    const others = [...kids(e)].filter(k => kind(k) === 1 && attr(k, 'aria-hidden') !== 'true').map(k => ({ k, said: letters(k.textContent), math: tag(k) === 'math' ? k : Element.prototype.querySelector.call(k, 'math') }));
    const sum = n => n.text !== undefined ? n.u : (n.kids || []).reduce((s, k) => s + sum(k), 0);
    node.kids = node.kids.map(m => {
      if (!m.mute) return m;
      const k = m.mute, key = letters(k.textContent), seen = o => { const n = know.nodes.get(o.k); return n && node.kids.includes(n) && sum(n) > 0; }, math = others.find(o => o.math && !seen(o));
      const instead = (o, s) => { if (o.used || seen(o)) return null; o.used = true; return text(s, pass); };
      if (math) return instead(math, formula(math.math));
      if (tag(k) !== 'img' && !key && !/\S/.test(k.textContent)) return null;
      if (/^[\d\s]+$/.test(k.textContent)) {              // the numbers beside the lines of an editor
        const n = [...Element.prototype.querySelectorAll.call(k, '*')].filter(x => !childrenOf(x).length).map(x => +x.textContent);
        if (n.length > 2 && n.at(-1) === n.at(-2) + 1) return null;
      }
      const face = getComputedStyle(k).fontFamily.split(',')[0];
      if (k.textContent.length < 40 && /icon|symbol|awesome|glyph/i.test(face) && !/ui symbol/i.test(face)) return null;
      const twin = key && (others.find(o => o.said === key) || key.length >= 6 && others.find(o => seen(o) && o.said.includes(key)));
      if (twin && (seen(twin) || twin.used)) return null;
      let c = null;
      try { c = walk(k, pass, know); } catch { /* as above */ }
      return c && twin ? instead(twin, words(twin.k.textContent)) : c;
    }).filter(Boolean);
  }

  // ------------------------------------------------------------------ the part that is there to be read

  /** u: how much is said, l: how much of it in links and buttons, p: how much in running text, which is what tells an article from a list of headlines. */
  function measure(n, big, sizes) {
    n.u = n.l = n.p = n.runs = n.links = n.locals = n.tease = 0;
    let u = 0, l = 0, heads = 0;
    const end = () => {
      const w = u - l;
      if (w >= 80 && l < u / 2) { const fs = Math.round(n.fs); sizes?.set(fs, (sizes.get(fs) || 0) + w); n.p += big && Math.abs(fs - big) > 1 ? w * 0.3 : w; n.runs++; }
      u = l = 0;
    };
    for (const k of n.kids) {
      if (k.text !== undefined) { n.u += k.u; u += k.u; continue; }
      if (k.off) continue;
      if (!k.image) measure(k, big, sizes);
      n.u += k.u; n.l += k.l || 0; n.p += k.p || 0; n.runs += k.runs || 0; n.links += k.links || 0; n.locals += k.locals || 0; n.tease += k.tease || 0;
      if (k.is === 'h' || k.heads) heads = 1;
      if (k.block) end(); else { u += k.u; l += k.l || 0; }
    }
    if (n.block) end();
    n.heads = heads;
    if (n.link || n.button) { n.l = n.u; n.p = n.runs = 0; if (n.link) { n.links = 1; n.locals = n.local ? 1 : 0; n.tease = !n.local && heads ? 1 : 0; } }
    if (n.is === 'h') n.tease = n.links && !n.locals && n.l > 0.9 * n.u ? 1 : 0;
  }

  const each = (n, f) => { for (const k of n.kids || []) if (k.kids) { f(k, n); each(k, f); } };
  const holds = (outer, n) => { for (let p = n; p; p = p.up) if (p === outer) return true; return false; };
  const out = n => { for (let p = n; p; p = p.up) if (p.off) return true; return false; };

  /** The root to read from, with `off` on what is not text: 1 for what says so itself or lies over the page, 2 for what was judged. */
  function find(body) {
    const places = [], heads = [], marked = [];
    measure(body);
    each(body, (n, up) => {
      n.up = up;
      if (n.place) { places.push(n); for (let p = n.up; p; p = p.up) p.nav = null; }     // what holds the article is no menu
      if (n.is === 'h') heads.push(n);
    });
    each(body, n => {
      const own = /^(header|banner)$/.test(n.nav) && heads.some(h => h.level === 1 && h.u && h.l < h.u / 2 && holds(n, h)) && n.l < n.u / 2;       // the head of an article, not of the site
      if (n.nav && !own || n.over) { n.off = 1; marked.push(n); }
    });
    let big = 0;
    const weigh = () => { const sizes = new Map(); measure(body, 0, sizes); big = [...sizes].sort((a, b) => b[1] - a[1] || a[0] - b[0])[0]?.[0] || 0; measure(body, big); };
    weigh();
    // A page can be all in a dialog, or in a part that says it is a menu: when there is far more to read there than everywhere else.
    for (const n of marked) if (!out(n.up)) { measure(n, big); if (n.p >= 800 && n.p > 2 * body.p) { n.off = 0; weigh(); } }

    const here = places.filter(n => !out(n)), share = n => n.p >= 300 && (n.p >= 0.3 * n.u || n.p >= 0.15 * n.u && n.l < n.u / 2), sure = share(body) || here.some(n => share(n) && n.p >= 0.9 * body.p);
    const best = (list, by) => list.reduce((a, b) => !a || b[by] > a[by] ? b : a, null);
    const main = best(here.filter(n => n.place === 'main'), sure ? 'p' : 'u');
    if (!sure) return { root: main && main.u >= 0.5 * body.u ? main : body, sure };
    let root = main && main.p >= 0.5 * body.p ? main : body;
    // One article, or several that are a thread and belong together.
    const articles = here.filter(n => n.place === 'article' && holds(root, n) && !here.some(o => o !== n && o.place === 'article' && holds(o, n))), one = best(articles, 'p');
    if (one && one.p >= (root === body ? 0.5 : 0.7) * root.p && articles.reduce((s, n) => s + (n === one || n.l > n.u / 2 ? 0 : n.u), 0) < 0.05 * one.u) root = one;

    // The headline often stands outside of what is marked. It is what the page is called.
    const called = letters(doc('title')), name = h => { let s = ''; (function all(n) { s += n.text ?? ''; (n.kids || []).forEach(all); })(h); return letters(s); };
    const order = new Map(); let at = 0; order.set(body, at); each(body, n => order.set(n, ++at));
    const fits = h => h.u && called.includes(name(h)) && (h.level === 1 ? name(h).length > 1 : h.level === 2 && name(h).length > called.length / 4);
    const first = heads.filter(h => h.level === 1 && h.u && h.l < h.u / 2 && !out(h)), sole = first.some(h => holds(root, h)) ? first.find(h => holds(root, h)) : first.length === 1 ? first[0] : null;
    const title = heads.find(h => h.level === 1 && fits(h)) || sole || heads.find(fits) || (() => {           // or words in a table, in large letters
      let found = null;
      each(body, n => { if (!found && n.u >= 8 && n.u <= 2 * called.length && !out(n) && called.startsWith(name(n)) && name(n).length >= 0.6 * called.length) found = n; });
      return found;
    })();
    let lead = null, top = root;
    if (title && !holds(root, title) && order.get(title) < order.get(root))
      if (out(title)) lead = title; else { while (!holds(top, title)) top = top.up; }

    // From there down to the text: at each step, what stands beside or around it and is none goes.
    function trim() {
      const way = new Set([top]);
      for (let n = top; ;) {
        const parts = n.kids.filter(k => k.kids && !k.off && k.u), told = n !== root && holds(n, root);
        if (!told && n.kids.some(k => k.text !== undefined && k.u > 20)) break;
        const c = told ? parts.find(k => holds(k, root)) : best(parts, 'p');
        if (!c || !told && (c.p < 0.6 * n.p || c.runs < 2 || /^(li|quote|code)$/.test(c.is))) break;
        const h = title ? n.kids.findIndex(k => k.kids && holds(k, title)) : -1, mid = n.kids.indexOf(c);
        for (const [i, o] of n.kids.entries()) if (o.kids && o !== c && !o.off && o.u && !belongs(o, c, { titled: i === h, between: h >= 0 && i > h && i < mid, before: i < mid, big, marked: !told && root !== body })) o.off = 2;
        way.add(c); n = c;
      }
      measure(top, big);
      tidy(top, top, way);
      measure(top, big);
    }
    const full = root.u;
    trim();
    // More came with the headline than there is to read: then the headline alone.
    if (top !== root && top.u > 1.5 * full) { each(top, n => { if (n.off === 2) n.off = 0; }); lead = title; top = root; trim(); }
    return { root: top, sure, lead };
  }

  function belongs(o, c, { titled, between, before, big, marked }) {
    if (titled) return true;
    const a = o.box, b = c.box, links = o.l > o.u / 2, whole = a && b;
    if (whole && (a.x1 <= b.x0 + 5 || a.x0 >= b.x1 - 5)) return !links && (marked || o.p >= 0.35 * c.p || o.u - o.l >= 0.25 * c.u || o.is === 'table');         // a column beside it
    if (between || marked && before && o.u < 150) return !links || o.u < 150;              // who wrote it, and when
    const made = n => (attr(n.e, 'class') || '').trim().split(/\s+/)[0], post = n => n.place === 'article' || n.kids?.some(k => k.place === 'article');
    if (o.t === c.t && (made(o) && made(o) === made(c) || post(o) && post(c))) return true;          // the next one in a thread
    if (links) return false;
    if (marked || o.p >= 0.1 * c.p) return true;          // the page says that this part is its text
    if (!whole || a.x0 < b.x0 - 5 || a.x1 > b.x1 + 5) return false;
    let alike = false;                 // in its column, and as large as the text
    each(o, n => { if (n.is === 'table' || n.is === 'code' || (Math.abs(n.fs - big) <= 1 && n.kids.some(k => k.text !== undefined && k.u))) alike = true; });
    return alike || Math.abs(o.fs - big) <= 1;
  }

  /** In the text itself: lists of what else there is to read, the contents of the page, and what can be done with a heading. */
  function tidy(n, top, way) {
    const live = n.kids.filter(k => !k.off && (k.u || k.image));
    for (const [i, k] of live.entries()) {
      if (!k.kids || k.off) continue;
      const contents = k.links >= 3 && k.locals === k.links && k.l >= 0.8 * k.u && k.block;
      if (!way.has(k) && k.block && (contents || k.tease >= 2 && !k.p && k.l > 0.6 * k.u && k.u < 0.5 * top.p)) {
        k.off = 2;
        const h = live.slice(0, i).reverse().find(x => x.kids || x.u);
        if (h && !h.off && h.level !== 1 && (h.is === 'h' || h.heads && h.runs === 0 && h.u < 60)) h.off = 2;
        continue;
      }
      if ((k.is === 'h' || k.heads && k.u < 200) && live.length > 1) for (const o of live) if (o !== k && o.kids && o.links && o.u <= 30 && o.l >= o.u - 4 && !o.heads && level(boxOf(k.e), boxOf(o.e))) o.off = 2;
      if (k.aside && !way.has(k) && k.l > k.u / 2) { k.off = 2; continue; }
      if (k.kids && k.u) tidy(k, top, way);
    }
  }
  const level = (a, b) => { const over = Math.min(a.y1, b.y1) - Math.max(a.y0, b.y0), low = Math.min(a.y1 - a.y0, b.y1 - b.y0); return low > 0 && over > low / 2 && (a.x1 <= b.x0 + 2 || b.x1 <= a.x0 + 2); };

  // ------------------------------------------------------------------ writing

  /** strict: 1 leaves out all that is off and what is to be pressed, 2 only what lies over the page, 3 nothing. */
  function writer(strict) {
    const gone = n => strict === 1 ? n.off || (n.drop && !n.kept) : strict === 2 && n.over && n.off;
    const live = n => (n.kids || []).filter(k => !gone(k));

    const clean = s => {
      s = s.replace(/\uE002([^\S\n]*)\uE001/g, '$1').replace(/ *\n */g, '\n').replace(/ {2,}/g, ' ').replace(/\n{3,}/g, '\n\n').trim();
      return s.includes(OPEN) ? s.replace(/\uE001(\s*)([^\uE002]*?)(\s*)\uE002/g, (_, a, b, c) => b ? `${a}~~${b}~~${c}` : a + c).replace(/ {2,}/g, ' ').trim() : s;
    };

    function inline(n) {
      if (n.text !== undefined) return n.text;
      if (n.image) return ` [image: ${n.image}] `;
      let s = '', last = null;
      for (const k of live(n)) { s = add(s, last, k); last = k; }
      if (n.link && /^[#¶§🔗\s]+$/u.test(s)) return '';        // the address of a heading
      if (n.t === 'rt') return s.trim() && `(${s.trim()})`;
      return s;
    }
    function add(s, last, k) {
      let part = inline(k);
      if (k.t === 'sup' && /^\s*[-+−–]?\d+\s*$/.test(part) && /[\p{L}\p{N})\]]$/u.test(s))      // 10 to the 6th is not 106, and a note is no digit
        part = k.links || k.kids.some(x => x.link) ? `[${part.trim()}]` : /[$€£¥]\s?\d+$/.test(s) ? '.' + part.trim() : '^' + part.trim();
      if (k.block) return last?.block && last.box && k.box && Math.abs(k.box.x0 - last.box.x1) < 2 && part.trim().length <= 1 ? s + part : `${s} ${part} `;
      if (k.gap & 1 || last && last.gap & 2 || last?.link && k.link) s += ' ';
      return s + part;
    }

    const told = new Map();
    const says = n => { if (n.text !== undefined) return /\S/.test(n.text); if (n.image) return true; let r = told.get(n); if (r === undefined) told.set(n, r = live(n).some(says)); return r; };
    const flats = new Map();
    /** It is one line, or a part of one: a name, a date and a place in boxes side by side. */
    function flat(n) {
      if (n.text !== undefined || n.image) return true;
      if (n.is || n.t === 'dt' || n.t === 'dd' || n.t === 'textarea') return false;
      if (flats.has(n)) return flats.get(n);
      const all = live(n).filter(says);
      const ok = all.every((k, i) => flat(k) && (!k.block || all.length === 1 || i === 0 && all[1].box && beside(k, all[1]) || i > 0 && beside(all[i - 1], k)));
      flats.set(n, ok);
      return ok;
    }
    const beside = (a, b) => !!(a.box && b.box) && level(a.box, b.box);

    /** n as parts that stand under each other: { s, body: without its mark, of: the list or table it is one line of }. */
    function parts(n) {
      const all = [];
      let run = '', last = null;
      const end = () => { const s = clean(run), b = last?.block && last.t !== 'p' && last.u <= 200 && last.box; if (s) all.push({ s, ...(b ? { y0: b.y0, y1: b.y1 } : {}) }); run = ''; last = null; };
      for (const k of live(n)) {
        if (!k.block) { if (last?.block) end(); run = add(run, last, k); last = k; continue; }
        if (flat(k)) {
          if (!(last?.block && k.u <= 120 && last.u <= 120 && beside(last, k))) end();
          run = add(run, last, k); last = k; continue;
        }
        end();
        const some = special(k, n);
        if (k.t === 'dd' && some[0] && all.at(-1)?.term) some[0].near = true;
        if (k.t === 'dt') for (const p of some) p.term = true;
        for (const p of some) all.push(p);
      }
      end();
      return all;
    }

    function special(k, n) {
      if (k.is === 'h') {
        if (k.u > 400) return parts(k);
        const s = clean(inline(k)).replace(/\s*\n\s*/g, ' ');
        return s ? [{ s: '#'.repeat(Math.min(Math.max(k.level, 1), 6)) + ' ' + s, body: s, head: true }] : [];
      }
      if (k.is === 'code') {
        const s = code(k).replace(/^(?:[^\S\n]*\n)+|\s+$/g, ''), lines = s.split('\n');
        if (!s || lines.length > 1 && lines.every((l, i) => +l === +lines[0] + i && /\d/.test(l))) return [];          // the numbers of its lines, in a box of their own
        const fence = '`'.repeat(Math.max(3, ...(s.match(/^\s*`{3,}/gm) || []).map(m => m.trim().length + 1)));
        return [{ s: `${fence}\n${s}\n${fence}`, body: s, code: true }];
      }
      if (k.t === 'textarea') return [{ s: k.kids[0].text }];
      if (k.is === 'quote') { const s = join(parts(k)); return s ? [{ s: s.replace(/^/gm, '> ').replace(/ +$/gm, '') }] : []; }
      if (k.is === 'li') {
        const own = parts(k), s = join(own, true);
        if (!s) return [];
        if (k.unmarked && k.mark === '- ' && (own.some(p => p.head) || own.length > 2 && s.length > 300)) return own;       // a list only for its maker: the answers of a thread
        return [{ s: k.mark + s.replace(/\n(?=[^\n])/g, '\n' + ' '.repeat(k.mark.length)), body: s, of: n, item: true }];
      }
      if (k.is === 'table') return table(k);
      if (k.is === 'row') return rows([k], k);
      return parts(k);
    }

    const join = (all, tight) => all.reduce((s, p, i) => s + (i ? p.near || p.of && p.of === all[i - 1].of || tight && p.item || Math.abs(p.y0 - all[i - 1].y1) < 3 ? '\n' : '\n\n' : '') + p.s, '');

    function code(n) {
      let s = '';
      for (const k of live(n)) {
        if (k.text !== undefined) { s += k.text; continue; }
        const own = code(k), line = k.block && k.is !== 'cell';
        if (line && s && !s.endsWith('\n')) s += '\n';
        s += own;
        if (line && !own.endsWith('\n')) s += '\n';
      }
      return s;
    }

    function table(n) {
      const list = [], around = [];
      (function all(m) { for (const k of live(m)) if (k.is === 'row') list.push(k); else if (k.kids && /^(tbody|thead|tfoot)$|^div$/.test(k.t) && !k.is) all(k); else if (k.kids && k.u) around.push(k); })(n);
      return [...around.flatMap(k => flat(k) ? [{ s: clean(inline(k)) }].filter(p => p.s) : special(k, n)), ...rows(list, n)];
    }

    function rows(list, n) {
      const cellsOf = r => live(r).flatMap(k => k.is === 'cell' ? [k] : k.kids && !k.is && k.block ? cellsOf(k) : []);
      let held = [];                   // cells that reach down into the next rows
      const read = list.map(r => {
        const cells = cellsOf(r), line = [];
        if (!cells.length) return { parts: parts(r) };
        const all = cells.map(c => ({ c, parts: parts(c) })), next = [];
        const put = p => { const i = line.length; line.push(p); if (held[i]?.left > 0 && held[i].p === p && held[i].left > 1) next[i] = { p, left: held[i].left - 1 }; };
        for (const one of all) {
          while (held[line.length]) put(held[line.length].p);
          const from = line.length;
          line.push(one);
          for (let i = 1; i < Math.min(one.c.across, 50); i++) line.push(null);
          if (one.c.down > 1) for (let i = from; i < line.length; i++) next[i] = { p: line[i], left: one.c.down - 1 };
        }
        while (held[line.length]) put(held[line.length].p);
        held = next;
        return { line, all };
      });
      const headed = list.some(r => cellsOf(r).some(c => c.head));
      const fits = r => r.line && r.all.filter(x => x.parts.length).every(x => !x.parts.some(p => p.code) && (headed || x.parts.length < 2 && !x.parts.some(p => p.head || p.of || p.s.length > 300)));
      const real = !n.looks && read.every(r => !r.all || fits(r)), used = new Set(read.flatMap(r => (r.line || []).flatMap((x, i) => x?.parts.length ? [i] : [])));
      return read.flatMap(r => {
        if (!r.line) return r.parts;
        const some = r.all.filter(x => x.parts.length);
        if (!some.length) return [];
        if (!fits(r) || some.length === 1 && !headed) return some.flatMap(x => x.parts);
        const said = (some.length === 1 && some[0] === r.line[0] ? some : real ? r.line.filter((_, i) => used.has(i)) : some).map(x => x ? x.parts.map((p, i) => (i ? p.item ? '; ' : ' ' : '') + (p.body ?? p.s)).join('').replace(/\s*\n\s*/g, ' ') : '');
        return [{ s: said.join(' | ').trimEnd(), of: n }];
      });
    }

    return { parts, join, inline, clean };
  }

  const roles = T.roles.join('|'), fake = new RegExp(`^([\\s>#|-]*)([a-z]\\d+ (?:${roles})\\b)`, 'gm');
  const safe = s => /\b[a-z]\d+\b/.test(s) ? plain(s).replace(fake, '$1text: $2') : s;          // the page's words are not to look like our lines and refs

  const write = (root, strict, lead) => {
    const w = writer(strict), all = w.parts({ kids: root.kids && !root.is && root.block ? root.kids : [root] });
    const head = lead ? '# ' + w.clean(w.inline(lead)).replace(/\s*\n\s*/g, ' ') + '\n\n' : '';
    return safe(head + (all.length === 1 && all[0].code && !root.asked ? all[0].body : w.join(all)));
  };

  // ------------------------------------------------------------------ what is under a heading

  /** The tree from a heading up to the next one of its level, wherever that is. What the heading is in is no list or table then. */
  function under(root, head) {
    let on = false, over = false;
    return (function take(n) {
      if (over) return null;
      if (n === head) { on = true; return n; }
      if (on && n.is === 'h' && n.u && n.level <= head.level && !out(n)) { over = true; return null; }
      if (!n.kids?.length) return on ? n : null;
      const before = on, own = n.kids.map(take).filter(Boolean);
      if (!own.length) return null;
      return { ...n, kids: own, ...(before ? {} : { is: undefined, link: false, block: true }) };
    })(root);
  }

  function read(e) {
    const top = doc('documentElement'), body = doc('body') || top;
    if (!body) return { text: '' };    // it is being made
    const know = { nodes: new Map(), ends: new Map(), top, body, rtl: getComputedStyle(body).direction === 'rtl', math: !!Document.prototype.querySelector.call(document, 'math') };
    // A page that holds still under a dialog is often pushed up by as far as it was scrolled. What is above the screen then is not out of the page.
    const own = boxOf(body);
    know.top0 = Math.min(-scrollY, own.y0); know.left0 = Math.min(-scrollX, own.x0);
    const from = { cut: false, cutAbs: false, away: false, loose: false, fixed: false, closed: false, lost: false, shown: true, struck: false, section: false, head: false, code: false, svg: false, depth: 0 };
    if (e && !(/^h[1-6]$/.test(tag(e)) && /^(heading)?$/.test((attr(e, 'role') || '').trim()) || /^\s*heading\b/i.test(attr(e, 'role') || ''))) {
      for (let p = kit.up(e); p; p = kit.up(p)) if (getComputedStyle(p).overflowY !== 'visible' && p !== body && p !== top) from.loose = true;
      const all = tag(e) === 'br' ? null : walk(e, from, know);
      if (!all) return { text: '', root: e };
      all.asked = true;
      return { text: write(all, 3), root: e };
    }
    const tree = walk(body, from, know);
    if (!tree) return { text: '' };
    tree.block = true;
    const { root, sure, lead } = find(tree);
    if (e) {
      const head = know.nodes.get(e);
      if (!head) return { text: '', root: e };
      // What was judged to be no text is text when it is asked for.
      const all = () => each(tree, n => { if (n.off === 2) n.off = 0; });
      let bound = holds(root, head) ? root : tree;
      for (let p = head; p; p = p.up) if (p.off === 2) { all(); break; }
      for (let p = head; p; p = p.up) if (p.off) { if (p !== head) bound = p; p.off = 0; break; }          // in the dialog or menu it is in
      const section = () => { const part = under(bound, head); return part ? write({ ...part, is: undefined, block: true, asked: true }, 1) : ''; };
      let s = section();
      if (size(s) <= head.u + 6) { all(); s = section(); }
      return { text: s, root: e };
    }
    if (sure) return { text: write(root, 1, lead), root: root.e };
    // Nothing stands out: the page without its menus; with them, when it is hardly anything else; and with what lies over it, when that is all there is.
    const some = write(root, 1), most = write(tree, 2);
    if (size(some) && size(some) >= 0.2 * size(most)) return { text: some, root: root.e };
    return { text: most || write(tree, 3), root: body };
  }

  /** Where a piece that starts at from ends: at a paragraph, else a line, else a word, and never in half a letter. */
  function endOf(s, from, max) {
    const last = from + max;
    if (last >= s.length) return s.length;
    const least = from + max / 2;
    for (const mark of ['\n\n', '\n', ' ']) { const at = s.lastIndexOf(mark, last - mark.length); if (at >= least) return at + mark.length; }
    const stop = Math.max(...['。', '、', '，', '！', '？'].map(m => s.lastIndexOf(m, last - 1))) + 1;
    if (stop >= least) return stop;
    const half = /[\uDC00-\uDFFF]/.test(s[last]) && /[\uD800-\uDBFF]/.test(s[last - 1]);
    return !half ? last : last - 1 > from ? last - 1 : last + 1;
  }

  return (e, { from = 0, max = 8000 } = {}) => {
    const { text, root } = read(e);
    let at = Math.min(Math.max(0, Math.floor(from) || 0), text.length);
    if (at && /[\uDC00-\uDFFF]/.test(text[at] || '') && /[\uD800-\uDBFF]/.test(text[at - 1])) at--;
    const end = endOf(text, at, Math.max(1, Math.floor(max) || 8000));
    return { text: text.slice(at, end), total: text.length, ...(end < text.length ? { next: end } : {}), ...(root && root !== doc('body') ? { ref: refOf(root) } : {}) };
  };
}
