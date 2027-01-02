// What the browser harness runs in a page, in a world of its own that the page cannot see. The same in every browser.
// It is a function of the tables that are generated from the vocabulary (PageTables). One object is made for each document of a frame.
(T) => {
  const solid = s => s.replace(/[\u200B\u2060\uFEFF\uE000-\uF8FF\u{F0000}-\u{10FFFD}]/gu, '');      // letters that take no room are none, nor are those of a font for icons
  const words = s => solid(s || '').replace(/\s+/g, ' ').trim();
  const roles = new Set(T.roles), ariaRoles = new Set(T.ariaRoles), contents = new Set(T.contents), fold = new Set(T.fold), areas = new Set(T.areas), inLine = new Set(T.inLine);
  // A form answers to the names of its fields: with a field called "matches", form.matches is that field. So nothing is asked of an element directly.
  const call = (of, name) => { const f = of.prototype[name]; return (e, ...a) => f.apply(e, a); };
  const get = (of, name) => { const f = Object.getOwnPropertyDescriptor(of.prototype, name).get; return e => e && f.call(e); };
  const is = call(Element, 'matches'), attr = call(Element, 'getAttribute'), has = call(Element, 'hasAttribute'), visible = call(Element, 'checkVisibility'), rectOf = call(Element, 'getBoundingClientRect');
  const rootOf = call(Node, 'getRootNode'), tag = get(Element, 'localName'), shadow = get(Element, 'shadowRoot'), childrenOf = get(Element, 'children'), nodesOf = get(Node, 'childNodes'), parent = get(Node, 'parentElement'), kind = get(Node, 'nodeType');
  // The same for what differs from element to element; only a form needs it.
  const prop = (e, name) => {
    if (tag(e) !== 'form') return e[name];
    for (let p = Object.getPrototypeOf(e); p; p = Object.getPrototypeOf(p)) { const d = Object.getOwnPropertyDescriptor(p, name); if (d) return d.get ? d.get.call(e) : d.value; }
  };
  const closest = (e, css) => e && Element.prototype.closest.call(e, css);
  const styleOf = (e, part) => prop(e, 'ownerDocument').defaultView.getComputedStyle(e, part);
  const up = e => prop(e, 'assignedSlot') || parent(e) || (rootOf(e) instanceof ShadowRoot ? rootOf(e).host : null);
  const kids = e => shadow(e) ? shadow(e).childNodes : tag(e) === 'slot' && e.assignedNodes().length ? e.assignedNodes() : nodesOf(e);
  const CONTROL = 'a[href], area[href], button, input:not([type=hidden]), select, textarea, summary, [contenteditable]:not([contenteditable=false])';
  const inside = (outer, e) => { for (let p = e; p; p = up(p)) if (p === outer) return true; return false; };
  const focusable = e => is(e, CONTROL + ', iframe, [tabindex]') && !is(e, ':disabled');

  // ------------------------------------------------------------------ what an element is

  /** Whether a person could see it, or it is taken out for those who cannot. Of one element, whoever asks. */
  function hidden(e) {
    let box = e;                       // display: contents has no box of its own, and what it holds is shown all the same
    while (box && styleOf(box).display === 'contents') box = up(box);
    if (box && !visible(box, { visibilityProperty: true })) return true;
    for (let p = e; p; p = up(p)) if (attr(p, 'aria-hidden') === 'true') return true;
    return false;
  }

  const GLOBAL = ['atomic', 'busy', 'controls', 'current', 'describedby', 'description', 'details', 'dropeffect', 'flowto', 'grabbed', 'keyshortcuts', 'label', 'labelledby', 'live', 'owns', 'relevant', 'roledescription'].map(a => 'aria-' + a);

  let known = new WeakMap();           // the roles of one reading
  const roleOf = e => { let r = known.get(e); if (r === undefined) known.set(e, r = findRole(e)); return r; };

  function findRole(e) {
    const given = attr(e, 'role');
    if (given) {
      const word = given.toLowerCase().split(/\s+/).find(r => ariaRoles.has(r));
      if (word && !((word === 'none' || word === 'presentation') && (focusable(e) || GLOBAL.some(a => has(e, a)))))
        return word in T.aria ? T.aria[word] : roles.has(word) ? word : 'group';
    }
    for (const row of T.html) {
      if (!is(e, row.css)) continue;
      if (row.role === null) return null;
      if (row.if === 'not_in_section' && closest(parent(e), 'article, aside, main, nav, section')) return null;
      if (row.if === 'named' && !nameOf(e, row.role)) return null;
      if (row.if === 'outermost_editable' && parent(e)?.isContentEditable) return null;
      return row.role;
    }
    return null;
  }

  const drawn = (e, part) => {         // the text that a style puts before or after
    const look = styleOf(e, part), c = look.content;
    if (!c || c[0] !== '"' || look.visibility !== 'visible' || look.display === 'none') return '';
    const alt = /^"(?:[^"\\]|\\.)*"\s*\/\s*"((?:[^"\\]|\\.)*)"/.exec(c), own = alt ? alt[1] : /^"((?:[^"\\]|\\.)*)"$/.exec(c)?.[1];      // with a counter in it, nobody tells its number
    return (own ?? '').replace(/\\([0-9a-f]{1,6})\s?|\\(.)/gi, (m, hex, c) => hex ? String.fromCodePoint(Math.min(parseInt(hex, 16), 0x10FFFF) || 32) : c);
  };
  const inlineBox = e => /^(inline|contents|ruby)/.test(styleOf(e).display) && tag(e) !== 'br';

  function contentOf(e, seen) {
    let out = drawn(e, '::before');
    for (const n of kids(e)) {
      if (kind(n) === 3) out += n.data;
      else if (kind(n) === 1 && (!hidden(n) || hidden(e) && visible(n, { visibilityProperty: true }))) {
        const part = nameOf(n, roleOf(n), seen, true);
        out += inlineBox(n) ? part : ` ${part} `;
      }
    }
    return out + drawn(e, '::after');
  }

  function nameOf(e, role, seen = new Set(), inside = false) {
    if (seen.has(e)) return '';
    seen.add(e);
    if (!seen.labelledby && has(e, 'aria-labelledby')) {
      const from = attr(e, 'aria-labelledby').split(/\s+/).filter(Boolean).map(i => rootOf(e).getElementById(i)).filter(Boolean);
      const text = words(from.map(x => { const s = new Set(); s.labelledby = true; return x === e ? words(attr(e, 'aria-label') || contentOf(e, s)) : nameOf(x, roleOf(x), s, true); }).join(' '));
      if (text) return text;
    }
    if (inside && is(e, 'input:not([type=button], [type=submit], [type=reset], [type=checkbox], [type=radio], [type=password]), textarea')) return words(e.value);
    if (inside && tag(e) === 'select') return words([...e.selectedOptions].map(o => o.label).join(' '));
    const label = words(attr(e, 'aria-label'));
    if (label) return label;
    let native = '';
    if (is(e, 'input[type=button], input[type=submit], input[type=reset]')) native = e.value || { submit: 'Submit', reset: 'Reset' }[e.type] || '';
    else if (is(e, 'img, area, input[type=image]')) native = attr(e, 'alt') || '';
    if (!native && e.labels?.length) native = [...e.labels].map(l => words(contentOf(l, new Set([...seen, e])))).join(' ');
    const child = { fieldset: 'legend', table: 'caption', figure: 'figcaption', svg: 'title' }[tag(e)];
    if (child) { const c = [...childrenOf(e)].find(x => tag(x) === child); if (c) native = words(contentOf(c, seen)) || words(c.textContent); }
    if (/^(option|optgroup)$/.test(tag(e))) native = e.label || '';
    if (words(native)) return words(native);
    if (inside || contents.has(role)) { const text = words(contentOf(e, seen)); if (text) return text; }
    return words(attr(e, 'title')) || words(attr(e, 'placeholder'));
  }

  function statesOf(e) {
    const out = [];
    for (const state in T.states) { try { if (is(e, T.states[state])) out.push(state); } catch { /* a selector this browser does not have */ } }
    return out;
  }

  /** What a field holds. Undefined when it has no value, null when it must not be read. */
  function valueOf(e, role) {
    if (is(e, T.states.secure) || (is(e, 'input, textarea') && !/^(none)?$/.test(styleOf(e).webkitTextSecurity || ''))) return null;
    if (tag(e) === 'select') return [...e.selectedOptions].map(o => words(o.label)).join(', ');
    if (is(e, 'input[type=file]')) return [...e.files].map(f => f.name).join(', ');
    if (is(e, 'input:not([type=button], [type=submit], [type=reset], [type=image], [type=checkbox], [type=radio]), textarea, progress, meter')) return String(e.value);
    if (role === 'textbox' && e.isContentEditable) return e.innerText;
    return attr(e, 'aria-valuetext') ?? attr(e, 'aria-valuenow') ?? undefined;
  }

  // ------------------------------------------------------------------ refs: a number for an element, for as long as this document lives

  const numbers = new WeakMap(), elements = new Map();
  let next = 1;
  const refOf = e => {
    let n = numbers.get(e);
    if (!n) { numbers.set(e, n = next++); elements.set(n, new WeakRef(e)); }
    return 'b' + n;
  };
  const byRef = ref => { const e = elements.get(+String(ref).slice(1))?.deref(); return e?.isConnected ? e : null; };

  // ------------------------------------------------------------------ reading: the page as a tree of what a person sees

  const clip = (r, c) => { const x0 = Math.max(r.x0, c.x0), y0 = Math.max(r.y0, c.y0), x1 = Math.min(r.x1, c.x1), y1 = Math.min(r.y1, c.y1); return { x0, y0, x1, y1, empty: x1 - x0 < 1 || y1 - y0 < 1 }; };
  const boxOf = e => { const r = rectOf(e); return { x0: r.left, y0: r.top, x1: r.right, y1: r.bottom }; };
  const clickable = (e, style, above) => is(e, 'a:not([href], [name], [id])') || (style.cursor === 'pointer' && above !== 'pointer') || has(e, 'onclick');
  // What the keyboard can go to is not always for pressing: code and boxes of text get it so that they can be scrolled. Something small is.
  const reachable = e => has(e, 'tabindex') && prop(e, 'tabIndex') >= 0 && !is(e, 'pre, code') && (e.textContent || '').length <= 80;

  const ends = new WeakMap();          // the numbers of an ordered list
  const markOf = e => {
    const list = parent(e);
    if (!list || tag(list) !== 'ol' || tag(e) !== 'li') return '- ';
    let all = ends.get(list);
    if (!all) {
      ends.set(list, all = new Map());
      const items = [...childrenOf(list)].filter(c => tag(c) === 'li'), step = has(list, 'reversed') ? -1 : 1;
      let n = has(list, 'start') ? list.start : step < 0 ? items.length : 1;
      for (const i of items) { if (has(i, 'value')) n = i.value; all.set(i, n); n += step; }
    }
    return styleOf(e).listStyleType === 'none' ? '- ' : `${all.get(e)}. `;
  };

  /** What a control without a name may be: a word its maker gave it, the name of its icon or of its picture. */
  const hintOf = e => {
    const own = ['data-testid', 'name', 'id'].map(a => attr(e, a)).find(v => v && !/\d{3}/.test(v));
    if (own) return own;
    const find = css => Element.prototype.querySelector.call(e, css), use = find('use'), icon = find('[class*="icon"], [class*="fa-"], [class*="bi-"]'), img = is(e, 'img') ? e : find('img');
    const used = use && (attr(use, 'href') || attr(use, 'xlink:href') || '').split('#')[1];
    const named = icon && (attr(icon, 'class') || '').split(/\s+/).map(c => /^(?:fa|bi|icon|lucide|mdi|ti)-([a-z][a-z-]+)$/i.exec(c)?.[1]).find(Boolean);
    const file = img && /([^/?#]+)\.(?:png|jpe?g|gif|webp|svg|avif)(?:[?#]|$)/i.exec(img.currentSrc || attr(img, 'src') || '')?.[1];
    return used || named || (file && decodeURIComponentSafe(file)) || '';
  };
  const decodeURIComponentSafe = s => { try { return decodeURIComponent(s); } catch { return s; } };

  const hasControl = n => !!(n.e && n.role && (n.guessed || n.control || n.frame)) || (n.kids || []).some(hasControl);
  const at = (doc, x, y) => { let t = doc.elementFromPoint(x, y); while (t && shadow(t)) { const i = shadow(t).elementFromPoint(x, y); if (!i || i === t) break; t = i; } return t; };
  const LAYER = '[role=dialog], [role=alertdialog], [role=menu], [role=listbox], [role=tooltip], [role=tree], [role=grid]';
  const test = (e, css) => { try { return is(e, css); } catch { return false; } };      // a selector this browser does not have

  /**
   * Marks what lies over the page: a fixed box, a popover or an open list or dialog, when it is on top where it is and has words, a picture or what can
   * be used behind it. A side bar beside the page has nothing behind it, and a low bar along the top, under which a page scrolls, is a part of every page.
   */
  function markFront(tree, layers, screen) {
    // A page says "modal" of things that leave the rest of it usable. Then it is not.
    const free = n => !layers.includes(n) && (n.control && n.sight && !!(free.top = at(document, (n.box.x0 + n.box.x1) / 2, (n.box.y0 + n.box.y1) / 2)) && inside(n.e, free.top) || (n.kids || []).some(free));
    for (const node of layers) if (node.modal && !test(node.e, 'dialog:modal') && free(tree)) node.modal = false;
    for (const node of layers) {
      const r = clip(node.box, screen), high = r.y1 - r.y0, modal = node.modal;
      if (r.empty) continue;
      const own = modal || is(node.e, LAYER) || test(node.e, ':popover-open');
      if (!own && ((r.x1 - r.x0) * high < T.frontPercent / 100 * screen.x1 * screen.y1 || (r.y0 <= 0 && high < screen.y1 / 4))) continue;
      const top = at(document, (r.x0 + r.x1) / 2, (r.y0 + r.y1) / 2);
      if (!top || !inside(node.e, top)) { node.under = true; continue; }          // it is itself behind something, or lets through what is pressed
      const behind = n => n !== node && (!n.over || n.modal) && (n.sight && (n.text !== undefined || (n.e && n.role && (n.role === 'image' || n.control))) && !clip(n.box, r).empty || (n.kids || []).some(behind));
      if (modal || behind(tree) || layers.some(m => m.over && m.modal && !clip(m.box, r).empty && !inside(m.e, node.e))) node.over = true;
    }
  }

  const NO_NAME = new Set(['row', 'cell', 'columnheader', 'rowheader']);       // their words are shown where they are
  const OWN_LIMITS = /^(select|textarea|math|canvas|video|audio|img|input|object|embed|br)$/;

  function read(root, screen, unseen) {
    if (!root) return null;            // a document that is being made has nothing in it for a moment
    const layers = [];
    // Under a dialog a page is often held still, pushed up by as far as it was scrolled. What is above the screen then is not out of the page.
    const held = document.body ? boxOf(document.body) : { x0: 0, y0: 0 }, base = { x: Math.min(-window.scrollX, held.x0), y: Math.min(-window.scrollY, held.y0) };
    const from = { cut: screen, faint: false, cursor: 'auto', scrolled: false, inert: false };
    const control = (e, box, sight, inert) => {
      const role = roleOf(e), states = statesOf(e);
      if (inert && !states.includes('disabled')) states.push('disabled');
      return { e, role, control: true, box, sight, block: false, name: nameOf(e, role), states, kids: [] };
    };

    function walk(e, from) {
      const t = tag(e);
      if (/^(script|style|template|noscript|head|link|meta|title|desc|metadata|defs|symbol|clipPath|mask|source|track)$/.test(t) || attr(e, 'aria-hidden') === 'true' && !from.mute) return null;
      if (t === 'br') return { text: ' ', space: true };
      const style = styleOf(e);
      // A box or button that is hidden, and has no label, belongs to the thing around it that is pressed.
      if (is(e, 'input[type=checkbox], input[type=radio]') && !e.labels.length && hidden(e)) return { ...control(e, from.box, from.sight, from.inert), ofOuter: true };
      if (style.display === 'none' || style.contentVisibility === 'hidden')
        // A field for files is often hidden behind a button of the site's. It is what takes the file.
        return is(e, 'input[type=file]') ? { ...control(e, from.box, from.sight, from.inert), hidden: true } : null;
      const shown = style.visibility === 'visible', faint = from.faint || +style.opacity < 0.05, tiny = parseFloat(style.fontSize) === 0;      // letters without a size; what is in it can have one of its own
      const box = boxOf(e), bare = style.display === 'contents', size = box.x1 > box.x0 && box.y1 > box.y0;
      const fixed = style.position === 'fixed', inert = from.inert || has(e, 'inert');
      // What is out of a box that cuts or scrolls its contents is not in sight, wherever it would be drawn.
      const cut = fixed ? screen : from.cut, root = e === document.documentElement || e === document.body;
      const seen = bare || unseen ? { empty: true } : clip(box, cut);
      const open = bare || root || (style.overflowX === 'visible' && style.overflowY === 'visible');
      const scrolls = !open && /auto|scroll/.test(style.overflowY) && prop(e, 'scrollHeight') > prop(e, 'clientHeight') + 4 && prop(e, 'clientHeight') > 40;
      const inner = open ? cut : clip(box, cut);
      // Put above or to the left of the page, where nobody can scroll to. In a box that scrolls it is only not in sight.
      const away = size && !(from.scrolled && !fixed) && (fixed ? box.y1 <= 0 || box.x1 <= 0 : box.y1 <= base.y || box.x1 <= base.x);
      let role = shown && !away ? roleOf(e) : null, guessed = false;
      if (scrolls && !role) role = 'scrollarea';
      if (shown && !away && !role && !root && t !== 'svg' && (clickable(e, style, from.cursor) || reachable(e))) { role = 'button'; guessed = true; }
      const isControl = is(e, CONTROL);
      const node = { e, role, guessed, box, sight: shown && !seen.empty, block: !/^(inline|contents|ruby)/.test(style.display) && !prop(e, 'ownerSVGElement'), pre: /^pre/.test(style.whiteSpace), kids: [] };
      if (role && !((faint || tiny && !childrenOf(e).length) && !isControl)) {
        // A cell is for pressing when it is a button, can have the keyboard or can be chosen: the days of a calendar.
        node.control = isControl || (NO_NAME.has(role) && (prop(e, 'tabIndex') >= 0 || has(e, 'aria-selected') || clickable(e, style, from.cursor))) || /^(button|link|checkbox|radio|switch|tab|menuitem|option|combobox|textbox|slider|spinbutton)$/.test(role);
        node.states = statesOf(e);
        if (inert && node.control && !node.states.includes('disabled')) node.states.push('disabled');
        node.name = NO_NAME.has(role) && !node.control && !has(e, 'aria-label') && !has(e, 'aria-labelledby') ? '' : nameOf(e, role);
        if (scrolls) node.scroll = [Math.round(Math.abs(prop(e, 'scrollTop')) / prop(e, 'clientHeight') * 10) / 10 + 1, Math.round(prop(e, 'scrollHeight') / prop(e, 'clientHeight') * 10) / 10];
      } else node.role = null;
      if (!faint && !away && node.sight && (fixed || is(e, LAYER) || test(e, ':popover-open') || test(e, T.states.modal))) { node.modal = test(e, T.states.modal); layers.push(node); }
      if (is(e, 'iframe, frame')) { if (away || faint) return null; node.role = 'webarea'; node.name ||= attr(e, 'name') || ''; node.states ||= []; node.frame = true; return node; }
      if (OWN_LIMITS.test(t)) return node.role ? node : null;
      const pass = { cut: inner, faint, cursor: style.cursor, scrolled: fixed ? scrolls : from.scrolled || scrolls, inert, box, sight: node.sight, mute: from.mute };
      // The words of a field's label are its name already. A field that is hidden is used through its label.
      const field = t === 'label' ? e.control : null;
      if (field && shown && is(field, 'input[type=checkbox], input[type=radio], input[type=file]') && hidden(field) && !is(field, 'input[type=file]')) return { ...control(field, box, node.sight, inert), block: node.block };
      if (field && !Element.prototype.querySelector.call(e, 'a[href], button') && !hidden(field) && words(e.textContent) && nameOf(field, roleOf(field)).includes(words(e.textContent)))
        return inside(e, field) ? walk(field, pass) : null;
      const quiet = !shown || faint || tiny || away;
      const before = drawn(e, '::before'), after = drawn(e, '::after');
      if (!quiet && words(before)) node.kids.push({ text: before, box, sight: node.sight });
      const closed = t === 'details' && !has(e, 'open') ? childrenOf(e) && [...childrenOf(e)].find(c => tag(c) === 'summary') : undefined;
      for (const k of closed !== undefined ? [closed].filter(Boolean) : kids(e)) {
        if (kind(k) === 3) {
          if (quiet) continue;
          if (!/\S/.test(k.data)) { if (k.data && node.kids.length) node.kids.push({ text: ' ', space: true }); continue; }
          let at = box, sight = node.sight;
          if (sight && box.y1 - box.y0 > 40 || bare) {     // a long text, or one among blocks: its own place
            const range = document.createRange(); range.selectNodeContents(k); const r = range.getBoundingClientRect();
            at = { x0: r.left, y0: r.top, x1: r.right, y1: r.bottom }; sight = !unseen && !clip(at, inner).empty;
          }
          node.kids.push({ text: k.data, box: at, sight, pre: node.pre });
        } else if (kind(k) === 1) {
          let c;
          if (attr(k, 'aria-hidden') === 'true' && !from.mute) { if (!quiet) node.kids.push({ mute: k }); continue; }
          try { c = walk(k, pass); } catch { c = null; }   // one element that cannot be read is no reason to read none
          if (!c) continue;
          if (prop(e, 'ownerSVGElement') || t === 'svg') node.kids.push({ text: ' ', space: true });
          node.kids.push(c);
        }
      }
      if (node.kids.some(k => k.mute)) node.kids = node.kids.map(k => k.mute ? shownAll(k.mute, e, node.kids, pass) : k).filter(Boolean);
      if (!quiet && words(after)) node.kids.push({ text: after, box, sight: node.sight });
      const fields = node.kids.filter(k => k.ofOuter);
      if (fields.length) {
        node.kids = node.kids.filter(k => !k.ofOuter);
        if (guessed && fields.length === 1) { node.role = fields[0].role; node.states = fields[0].states; node.guessed = false; }
        else if (!guessed) { const only = { ...node, role: null, kids: fields }; if (!node.role && !node.kids.some(k => !k.space)) return fields.length === 1 ? fields[0] : only; node.kids.push(...fields); }
      }
      // What only looks clickable and holds what really is, is a frame around it.
      if (guessed && node.role && node.kids.some(hasControl)) { node.role = null; node.guessed = false; }
      if (node.role || node.kids.some(k => !k.space)) return node;
      // An element of the site's own making that shows something and has nothing to read keeps its inside to itself.
      if (t.includes('-') && !quiet && !shadow(e) && (box.x1 - box.x0) * (box.y1 - box.y0) > 1000) return { ...node, role: 'group', name: t, states: [], sealed: true };
      return null;
    }

    /**
     * What a page takes out for those who listen is often there for those who look: a price, whose words for listening stand beside it out of sight.
     * The better words are shown then. What nobody says otherwise is shown as it is when it is short and really can be seen.
     */
    function shownAll(e, around, siblings, pass) {
      const key = letters(e.textContent), twin = key && [...childrenOf(around)].find(c => c !== e && letters(c.textContent) === key);
      if (e.textContent.length > 80 || !visible(e, { visibilityProperty: true, opacityProperty: true })) return null;
      const said = n => n.text !== undefined ? n.text : (n.name || '') + ' ' + (n.kids || []).map(said).join(' ');
      if (key && letters(siblings.filter(k => !k.mute).map(said).join(' ')).includes(key)) return null;
      const box = boxOf(e), flat = box.x1 - box.x0 < 2 || box.y1 - box.y0 < 2;
      if (twin && !flat) return { text: words(twin.textContent), box, sight: pass.sight && !clip(box, pass.cut).empty };
      let c;
      try { c = walk(e, { ...pass, mute: true }); } catch { return null; }
      const parts = []; (function all(n) { if (!n) return; if (n.control) { const to = attr(n.e, 'href'); if (!to || ![...document.querySelectorAll('a[href]')].some(a => a !== n.e && attr(a, 'href') === to && !closest(a, '[aria-hidden=true]'))) parts.push(n); } else if (n.text !== undefined) { if (!n.space && letters(n.text)) parts.push(n); } else n.kids.forEach(all); })(c);
      const there = parts.filter(n => { if (!n.sight) return false; const b = n.box, top = at(document, (b.x0 + b.x1) / 2, (b.y0 + b.y1) / 2); return top && inside(n.e || e, top); });
      if (!there.length || /icon|symbol|awesome/i.test(styleOf(e).fontFamily.split(',')[0])) return null;
      return { e, role: null, box, sight: true, block: false, kids: there };
    }

    const tree = walk(root, from);
    if (tree) markFront(tree, layers, screen);
    return tree;
  }

  const letters = s => words(s).toLowerCase().replace(/[^\p{L}\p{N}]/gu, '');

  // ------------------------------------------------------------------ writing: lines, each with its place

  // What can be another one while the line says the same stands between these two: refs, the keyboard, the number in a list. Who compares leaves it out.
  const aside = s => '\x01' + s + '\x02', bare = s => s.replace(/[\x01\x02]/g, '');
  const refIn = e => aside(refOf(e));
  const listed = states => !states.length ? '' : !states.includes('focused') ? ` [${states.join(', ')}]` : states.length === 1 ? aside(' [focused]') : ` [${held(states)}]`;
  const held = states => states.join(', ').replace(/focused, |, focused/, aside);

  // The page's own words must not look like a line or a ref of ours, nor like a mark of what is new.
  const plain = s => s.replace(/\[(?=[^\]\n]*\bb\d+\b[^\]\n]*\])/g, '(');
  const line = s => /^\W*(b\d+ |row: |… \d|in front of the page|\(the rest)|^\s*[*+~-]/.test(s) ? `text ${quote(s)}` : s;
  const quote = s => '"' + (s.length > T.nameChars ? s.slice(0, T.nameChars).trimEnd() + '…' : s).replace(/"/g, "'") + '"';

  /** told: elements whose words the same answer has elsewhere. Their lines are marked. */
  function write(tree, modal, told) {
    const lines = [];
    const controls = n => (n.e && n.role && n.control ? 1 : 0) + (n.kids || []).reduce((s, k) => s + controls(k), 0);
    const options = e => { const all = [...e.options].map(o => words(o.label)), text = all.join(' | '); return all.length > 1 && all.length <= 12 && text.length <= T.nameChars ? `(options: ${text})` : `(${all.length} options)`; };
    /** What can be read on a control that is called something else: "Notifications", and its name is "You must be signed in". */
    const reads = n => {
      if (!n.control || !contents.has(n.role)) return '';
      const all = k => k.text !== undefined ? k.text : k.control ? '' : (k.kids || []).map(all).join(k.block ? ' ' : '');
      const text = words(n.kids.map(all).join(' ')), name = new Set(n.name.split(/\s+/).map(letters));
      return text.split(/\s+/).some(w => letters(w) && !name.has(letters(w))) && letters(text) !== letters(n.name) ? (text.length > 60 ? text.slice(0, 60).trimEnd() + '…' : text) : '';
    };
    const say = n => {                 // one element, as the computer harness writes one
      const states = (n.states || []).filter(s => s !== 'secure');
      let value = valueOf(n.e, n.role);
      const whole = n.cutName ? n.name.slice(0, 60).trimEnd() + '…' : n.name;
      let out = refIn(n.e) + ' ' + n.role + (n.name ? ' ' + quote(whole) : '') + listed(states);
      if (n.guessed) out += ' (looks clickable)';
      if (reads(n)) out += ` (shows ${quote(reads(n))})`;
      if (!n.name && tag(n.e) !== 'canvas' && (n.role === 'image' || (n.control && !is(n.e, 'input:not([type=image]), select, textarea') && !/^(cell|columnheader|rowheader)$/.test(n.role)))) { const hint = words(hintOf(n.e)); out += hint ? ` (no name, perhaps ${quote(hint)})` : ' (no name)'; }
      if (n.sealed) return out + ' (its inside cannot be read)';
      if (is(n.e, 'input[type=file]')) out += ' (takes files)';
      if (n.scroll) out += ` (screen ${n.scroll[0]} of ${n.scroll[1]})`;
      const many = attr(n.e, 'aria-rowcount') || attr(n.e, 'aria-setsize');
      if (many > 0 && /^(table|grid|tree|list|listbox)$/.test(n.role)) out += ` (${many} rows in all)`;
      if (value === null) out += n.e.value ? ' (secret, filled in)' : ' (secret, empty)';
      else if (value !== undefined && n.role !== 'image') { value = words(value); out += ' = ' + quote(value); }
      if (tag(n.e) === 'canvas') out += ' (drawn: only a screenshot shows it)';
      if (tag(n.e) === 'select') out += ' ' + options(n.e);
      if (n.control && test(n.e, ':user-invalid') && n.e.validationMessage) out += ` (refused: ${quote(words(n.e.validationMessage))})`;
      return out;
    };

    // Text with links in it is one sentence, and stays one: A [web browser e12] is ...
    const whole = n => contents.has(n.role) || n.role === 'image' || n.role === 'math';
    const join = (a, b) => a.endsWith(']') && b.startsWith('[') ? a + ' ' + b : a + b;
    const large = n => (n.box.x1 - n.box.x0) * (n.box.y1 - n.box.y0) >= 10000;       // a picture that says something, and no line or dot
    const wordsOnly = new Set(['text', 'term', 'note']);       // the words are enough, without saying what they are
    function inline(n, top) {          // the node as part of a line, or null when it needs lines of its own
      if (n.space) return ' ';
      if (n.text !== undefined) return n.pre && /\n\s*\S/.test(n.text.trim()) ? null : plain(solid(n.text).replace(/\s+/g, ' '));
      if (!top && n.block && tag(n.e) !== 'br' && !n.role && n.kids.filter(k => !k.space).length > 1 && n.kids.some(k => k.block)) return null;
      if (n.role && !top && !fold.has(n.role)) {
        if (!inLine.has(n.role) && !(n.control && NO_NAME.has(n.role))) return null;
        if (!wordsOnly.has(n.role)) {
          const inner = n.kids.some(k => hasControl(k));
          if (inner || n.name.length > T.nameChars || valueOf(n.e, n.role) !== undefined) return null;
          if (tag(n.e) === 'canvas') return null;
          if (!n.name && (n.control || large(n))) return null;
          if (n.role === 'image') return n.name ? `[image ${quote(n.name)}]` : '';
          const states = n.states;
          // What a status says is the whole point of it: a counter, a result.
          let says = '';
          if (n.role === 'status') for (const k of n.kids) { const part = inline(k, false); if (part === null) return null; says = join(says, part); }
          return `[${n.role === 'link' ? '' : n.role + ' '}${n.name ? (n.role === 'link' ? cut(n.name) : quote(n.name)) + ' ' : ''}${refIn(n.e)}${!states.length ? '' : states.length === 1 && states[0] === 'focused' ? aside(' focused') : ' ' + held(states)}${reads(n) ? ` shows ${quote(reads(n))}` : ''}${says.trim() ? ': ' + says.trim() : ''}]`;
        }
      }
      let out = '', blocks = 0;
      for (const k of n.kids) {
        if (k.block) blocks++;
        if (k.block && k.role && !inLine.has(k.role)) return null;
        const part = inline(k, false);
        if (part === null) return null;
        out = join(out, k.block ? ` ${part} ` : part);
      }
      if (blocks > 1 && n.kids.filter(k => k.block && tag(k.e) !== 'br').length > 1 && !top?.cells) return null;
      return out;
    }
    const cut = s => s.length > T.nameChars ? s.slice(0, T.nameChars).trimEnd() + '…' : s;
    const sight = n => n.sight || (n.kids || []).some(sight);
    const span = n => { let y0 = n.box?.y0 ?? Infinity, y1 = n.box?.y1 ?? -Infinity; if (!n.role) for (const k of n.kids || []) { const s = span(k); y0 = Math.min(y0, s[0]); y1 = Math.max(y1, s[1]); } return [y0, y1]; };
    const add = (depth, text, n, more) => { const [y0, y1] = span(n); lines.push({ depth, text, y0, y1, sight: sight(n), controls: controls(n), ...more }); };

    const front = [];
    function lay(n, depth) {
      const at = lines.length; laid(n, depth);
      if (n.e && told?.has(n.e)) for (let i = at; i < lines.length; i++) lines[i].told = true;
    }
    function laid(n, depth) {
      if (n.space) return;
      if (n.over && !front.includes(n)) { front.push(n); return; }
      if (n.text !== undefined) { const t = n.pre ? n.text.replace(/\s+$/, '').replace(/^\n+/, '') : words(n.text); if (t) add(depth, n.pre && t.includes('\n') ? 'text:\n' + plain(t).replace(/^/gm, '| ') : line(plain(t)), n); return; }
      const r = n.role;
      if (!r) return run(n.kids, depth);
      if (n.frame) return add(depth, say(n), n, { frame: refOf(n.e) });
      if (r === 'heading') {
        const level = +(attr(n.e, 'aria-level') || tag(n.e)[1]) || 2;
        add(depth, `${refIn(n.e)} heading ${quote(n.name || '')} = "${level}"`, n, { heading: level });
        for (const k of n.kids) inside(k, depth + 1);
        return;
      }
      if (r === 'row') {               // its cells in one line, when each fits in one
        const cells = n.kids.filter(k => !k.space), parts = [];
        for (const c of cells) { const p = c.e && !c.control && /^(cell|columnheader|rowheader)$/.test(c.role) ? inline(c, { cell: true }) : inline(c, false); if (p === null) { parts.length = 0; break; } parts.push(words(p)); }
        if (parts.length && parts.some(Boolean)) return add(depth, (n.states.length ? `${refIn(n.e)} row${listed(n.states)}: ` : 'row: ') + parts.join(' | '), n);
        if (!parts.length) return run(n.kids, depth);
        return;
      }
      if (fold.has(r) || /^(text|cell|columnheader|rowheader|definition|term|status|note)$/.test(r)) {
        const own = n.kids.filter(k => !k.space), text = r !== 'listitem' && own.length && own.every(k => k.control) ? null : inline(n, true);
        if (text !== null && (!n.name || r !== 'group')) {
          const t = words(text); if (!t) return;
          const mark = r === 'listitem' ? aside(markOf(n.e)) : r === 'columnheader' || r === 'rowheader' ? r + ' ' : r === 'status' ? refIn(n.e) + ' status: ' : '';
          return add(depth, mark ? mark + t : line(t), n);
        }
        if (!n.name || /^(listitem|cell|definition|term|paragraph|text)$/.test(r)) {
          if (r !== 'listitem') return run(n.kids, depth);
          const at = lines.length; run(n.kids, depth);         // the first line of an item has the mark, the others stand under it
          for (let i = at; i < lines.length; i++) if (i === at) lines[i].text = aside(markOf(n.e)) + lines[i].text; else lines[i].depth++;
          return;
        }
      }
      const states = n.states.length, nothing = !n.name && !states && valueOf(n.e, r) === undefined;
      if (nothing && r === 'image' && tag(n.e) !== 'canvas' && !large(n)) return;
      // A card that is one link, with more words than a name has room for: the words come below it.
      if (n.control && contents.has(r) && n.name.length > T.nameChars && !is(n.e, 'input, select, textarea') && n.kids.length) n.cutName = true;
      add(depth, say(n), n, { area: areas.has(r) });
      if (n.cutName) return run(n.kids, depth + 1);
      if (whole(n) || is(n.e, 'input, select, textarea')) { for (const k of n.kids) inside(k, depth + 1); return; }
      run(n.kids, depth + 1);
    }

    /** In what has its name from its contents, only what can be used on its own. */
    function inside(n, depth) {
      if (n.e && n.role && (n.guessed || n.control || n.frame)) { if (!(n.guessed)) lay(n, depth); return; }
      for (const k of n.kids || []) inside(k, depth);
    }

    /** Neighbours that are words and links become one line. Links or buttons without a word between them, and all else, get their own. */
    function run(list, depth) {
      let text = '', from = [];
      const end = () => {
        const said = words(text), nodes = from;
        text = ''; from = [];
        if (!said) return;
        if (nodes.every(n => n.role && !wordsOnly.has(n.role))) { for (const n of nodes) lay(n, depth); return; }
        const places = nodes.map(span);
        lines.push({ depth, text: nodes[0].text !== undefined || !nodes[0].control ? line(said) : said, y0: Math.min(...places.map(p => p[0])), y1: Math.max(...places.map(p => p[1])), sight: nodes.some(sight), controls: nodes.reduce((s, n) => s + controls(n), 0) });
      };
      for (const n of list) {
        if (n.space) { text += ' '; continue; }
        const part = n.block ? null : inline(n, false);
        if (part === null) { end(); lay(n, depth); } else { text = join(text, part); from.push(n); }
      }
      end();
    }

    if (modal) { const find = n => { if (n.over) front.push(n); else (n.kids || []).forEach(find); }; find(tree); } else lay(tree, 0);
    // What lies over the page comes first: until it is gone, what is behind it cannot be used.
    for (let i = 0; i < front.length; i++) {
      const at = lines.length; lay(front[i], modal ? 0 : 1);
      const own = lines.splice(at); if (!own.length) continue;
      if (modal) { lines.unshift(...own); continue; }
      lines.unshift({ depth: 0, text: 'in front of the page:', y0: own[0].y0, y1: own.at(-1).y1, sight: true, controls: 0, first: true }, ...own);
    }
    // What is in a part has lines of its own there, and is not counted twice.
    for (let i = lines.length - 1; i >= 0; i--) { let own = lines[i].controls; for (let k = i + 1; k < lines.length && lines[k].depth > lines[i].depth; k++) own -= lines[k].own; lines[i].own = Math.max(0, own); }
    return lines;
  }

  // ------------------------------------------------------------------ parts: what was left out, and how it is asked for

  const size = l => bare(l.text).length + 2 * l.depth + 1;

  /** The lines that are kept, and between them how many were left out and how they are asked for. where: the part they are of, when it is not the page. */
  function between(lines, keep, where) {
    const out = []; let gap = null;
    const close = () => {
      if (gap) out.push({ depth: gap.depth, text: `… ${gap.lines} more ${gap.lines === 1 ? 'line' : 'lines'}${gap.controls ? `, ${gap.controls} to click or fill in` : ''} [${where ? `on ${where} ` : ''}from ${gap.at}]` });
      gap = null;
    };
    lines.forEach((l, i) => { if (keep.has(l)) { close(); out.push(l); } else { gap ||= { depth: l.depth, lines: 0, controls: 0, at: i }; gap.depth = Math.min(gap.depth, l.depth); gap.lines++; gap.controls += l.own; } });
    close();
    return out;
  }

  const about = () => {
    const w = window, d = document, top = d.documentElement;
    return { mac: /^Mac/.test(navigator.platform) || undefined, url: d.URL, title: words(d.title), state: d.readyState, status: performance.getEntriesByType('navigation')[0]?.responseStatus || 0, width: w.innerWidth, height: w.innerHeight,
             x: Math.round(w.scrollX), y: Math.round(w.scrollY), pageHeight: Math.max(top?.scrollHeight || 0, d.body?.scrollHeight || 0) };
  };
  const begin = from => { next = Math.max(next, from); known = new WeakMap(); };      // numbers are given once in a conversation, whichever frame or page they are of
  const screenOf = () => ({ x0: 0, y0: 0, x1: window.innerWidth, y1: window.innerHeight });
  const openDialog = n => !!n && (n.over && n.modal || (n.kids || []).some(openDialog));      // then only that is shown, and what lies over it
  const finish = (info, out) => {
    info.frames = out.flatMap((l, line) => l.frame ? [{ ref: l.frame, line, sight: l.sight }] : []);
    info.text = out.map(l => '  '.repeat(l.depth) + bare(l.text).replace(/\n/g, '\n' + '  '.repeat(l.depth + 1)));
    info.next = next;
    return info;
  };

  const born = Math.random().toString(36).slice(2);            // another document has another one, also at the same address

  /** What has the keyboard, and what it holds. */
  function keyboard() {
    let e = document.activeElement;
    while (e && shadow(e)?.activeElement) e = shadow(e).activeElement;
    if (!e || e === document.body || e === document.documentElement) return undefined;
    const role = roleOf(e), name = nameOf(e, role), value = valueOf(e, role), states = statesOf(e).filter(s => s !== 'focused' && s !== 'secure');
    return { ref: refOf(e), text: `${refOf(e)} ${role || tag(e)}${name ? ' ' + quote(name) : ''}${listed(states)}${value === null ? e.value ? ' (secret, filled in)' : ' (secret, empty)' : value !== undefined ? ' = ' + quote(words(value)) : ''}` };
  }

  /**
   * The whole page, each line with what one goes by who chooses among them or compares them with earlier ones:
   * [depth, 1 in sight, how many things to use it has and no line in it, level of a heading, 1 an area or 2 something else that lines are said to be in, how far from the middle of the screen, in tenths of one, 1 when it is of what was told elsewhere].
   * unseen: the frame this is in is not in sight, so nothing in it is.
   */
  function snapshot({ from, unseen, told }) {
    begin(from);
    const d = document, screen = screenOf(), info = { ...about(), document: born, drawn: 0 };
    const tree = read(d.body || d.documentElement, screen, unseen), modal = openDialog(tree), lines = tree ? write(tree, modal, told && new Set(told.map(byRef))) : [];
    if (modal) info.behind = true;
    for (const c of d.querySelectorAll('canvas')) { const r = clip(boxOf(c), screen); if (!r.empty) info.drawn = Math.max(info.drawn, Math.round((r.x1 - r.x0) * (r.y1 - r.y0) / (screen.x1 * screen.y1) * 100)); }
    info.lines = lines.length;
    info.keyboard = keyboard();
    const far = l => Math.min(9999, Math.round(Math.abs((l.y0 + l.y1) / 2 - screen.y1 / 2) / screen.y1 * 10)) || 0;
    info.facts = lines.map(l => [l.depth, l.sight ? 1 : 0, l.own, l.heading || 0, l.area ? 1 : l.first || l.frame ? 2 : 0, far(l), l.told ? 1 : 0]);
    info.frames = lines.flatMap((l, line) => l.frame ? [{ ref: l.frame, line, sight: l.sight }] : []);
    info.text = lines.map(l => l.text);
    info.next = next;
    return info;
  }

  /**
   * The page or a part of it in full, in sight or not, from a line on. depth: how many levels; of the whole page, 1 is its headings and areas. interactive: what can be used, and the headings over it.
   * Of a thing with nothing in it, all about it.
   */
  function tree({ max, from, unseen, within, on, start, depth, interactive }) {
    begin(from);
    const info = about(), e = on ? byRef(on) : document.body || document.documentElement;
    if (!e) return on ? { ...info, error: 'gone', next } : finish({ ...info, characters: 0, lines: 0 }, []);
    const node = read(e, screenOf(), unseen);
    if (!node) return { ...info, error: 'hidden', next };
    const modal = !on && openDialog(node), lines = write(node, modal), only = on && lines.length <= 1 && !lines[0]?.frame;
    info.characters = lines.reduce((s, l) => s + size(l), 0); info.lines = lines.length; if (modal) info.behind = true;
    if (only) return finish(info, [...lines, ...allAbout(e).map(text => ({ depth: 1, text, controls: 0 }))]);
    const wanted = l => l.frame || (!depth || (on ? l.depth < depth : l.heading || l.area || (depth > 1 && l.depth < depth))) && (!interactive || l.controls > 0 || l.heading);
    let left = max, at = Math.min(start || 0, lines.length), i = at; const keep = new Set();
    for (; i < lines.length; i++) { if (!wanted(lines[i])) continue; if (left < size(lines[i]) && keep.size) break; keep.add(lines[i]); left -= size(lines[i]); }
    if (i < lines.length) info.more = i;
    const part = lines.slice(at, i), out = depth || interactive ? between(part, keep, on || within) : part;
    if (depth || interactive) for (const l of out) l.text = l.text.replace(/from (\d+)\]$/, (m, n) => `from ${+n + at}]`);
    return finish(info, out);
  }

  /** What one thing is, holds and looks like, a line for each. What it does not have is not there. */
  function allAbout(e) {
    const s = styleOf(e), r = rectOf(e), secret = is(e, T.states.secure), out = [], say = (what, text) => { if (words(text)) out.push(`${what}: ${plain(words(text))}`); };
    const value = valueOf(e, roleOf(e));
    if (value !== null && value !== undefined) say('value', value);
    if (tag(e) === 'select') say('options', [...e.options].map(o => words(o.label) + (o.disabled ? ' (disabled)' : '')).join(' | '));
    if (has(e, 'href')) say('address', e.href); else if (is(e, 'img, video, audio, iframe')) say('address', e.currentSrc || e.src);
    say('description', [attr(e, 'aria-description'), ...(attr(e, 'aria-describedby') || '').split(/\s+/).filter(Boolean).map(i => rootOf(e).getElementById(i)?.textContent), attr(e, 'title')].filter(Boolean).join('. '));
    if (is(e, 'input, textarea')) say('takes', ['type', 'placeholder', 'pattern', 'min', 'max', 'step', 'maxlength', 'accept', 'autocomplete'].filter(a => has(e, a)).map(a => `${a} ${attr(e, a)}`).concat(e.required ? 'required' : [], e.readOnly ? 'read only' : []).join(', '));
    if (test(e, ':invalid') && e.validationMessage) say('refused', e.validationMessage);
    say('place', `${Math.round(r.left)}, ${Math.round(r.top)}, ${Math.round(r.width)} x ${Math.round(r.height)}${clip(boxOf(e), screenOf()).empty ? ' (out of sight)' : ''}`);
    say('look', [`colour ${s.color}`, s.backgroundColor !== 'rgba(0, 0, 0, 0)' && `on ${s.backgroundColor}`, `size ${s.fontSize}`, +s.fontWeight >= 600 && 'bold', s.fontStyle === 'italic' && 'italic', /line-through/.test(s.textDecorationLine) && 'struck out', /underline/.test(s.textDecorationLine) && 'underlined', +s.opacity < 1 && `opacity ${s.opacity}`, s.cursor === 'not-allowed' && 'shows that it cannot be used'].filter(Boolean).join(', '));
    const own = e.cloneNode(true); if (secret) Element.prototype.removeAttribute.call(own, 'value');
    const source = words(own.outerHTML); say('source', source.length > 600 ? source.slice(0, 600) + '…' : source);
    return out;
  }

  const describe = e => { const r = hidden(e) ? 'hidden' : roleOf(e); return { role: r, name: r && r !== 'hidden' ? nameOf(e, r) : '', states: statesOf(e) }; };
  // For the other scripts of this folder, each a function of this: what an element is and says is found out in one place.
  const kit = { T, read, screenOf, begin, about, next: () => next, words, letters, plain, quote, tag, attr, has, is, prop, closest, styleOf, up, kids, childrenOf, nodesOf, parent, kind, shadow, inside, boxOf, clip, hidden, roleOf, nameOf, contentOf, statesOf, valueOf, refOf, byRef, clickable, CONTROL };
  const where = ({ from }) => { begin(from); return { ...about(), next }; };

  /** Whether a thing is a frame: what is in it is another document's. */
  function frameOf({ on, from }) {
    begin(from);
    const e = byRef(on);
    return { frames: e && is(e, 'iframe, frame') ? [{ ref: on, sight: !clip(boxOf(e), screenOf()).empty }] : [], next };
  }

  return { describe, snapshot, tree, where, frameOf, byRef, kit };
}
