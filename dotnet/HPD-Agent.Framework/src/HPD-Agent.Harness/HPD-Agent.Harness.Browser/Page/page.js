// What the browser harness runs in a page, in a world of its own that the page cannot see. The same in every browser.
// It is a function of the tables that are generated from the vocabulary (PageTables). One object is made for each document of a frame.
(T) => {
  const words = s => (s || '').replace(/\s+/g, ' ').trim();
  const roles = new Set(T.roles), ariaRoles = new Set(T.ariaRoles), contents = new Set(T.contents), fold = new Set(T.fold), areas = new Set(T.areas), inLine = new Set(T.inLine);
  const styleOf = (e, part) => e.ownerDocument.defaultView.getComputedStyle(e, part);
  const up = e => e.assignedSlot || e.parentElement || (e.getRootNode() instanceof ShadowRoot ? e.getRootNode().host : null);
  const kids = e => e.shadowRoot ? e.shadowRoot.childNodes : e.localName === 'slot' && e.assignedNodes().length ? e.assignedNodes() : e.childNodes;
  const CONTROL = 'a[href], area[href], button, input:not([type=hidden]), select, textarea, summary, [contenteditable]:not([contenteditable=false])';
  const focusable = e => e.matches(CONTROL + ', iframe, [tabindex]') && !e.matches(':disabled');

  // ------------------------------------------------------------------ what an element is

  /** Whether a person could see it, or it is taken out for those who cannot. Of one element, whoever asks. */
  function hidden(e) {
    let box = e;                       // display: contents has no box of its own, and what it holds is shown all the same
    while (box && styleOf(box).display === 'contents') box = up(box);
    if (box && !box.checkVisibility({ visibilityProperty: true })) return true;
    for (let p = e; p; p = up(p)) if (p.getAttribute('aria-hidden') === 'true') return true;
    return false;
  }

  const GLOBAL = ['atomic', 'busy', 'controls', 'current', 'describedby', 'description', 'details', 'dropeffect', 'flowto', 'grabbed', 'keyshortcuts', 'label', 'labelledby', 'live', 'owns', 'relevant', 'roledescription'].map(a => 'aria-' + a);

  function roleOf(e) {
    const given = e.getAttribute('role');
    if (given) {
      const word = given.toLowerCase().split(/\s+/).find(r => ariaRoles.has(r));
      if (word && !((word === 'none' || word === 'presentation') && (focusable(e) || GLOBAL.some(a => e.hasAttribute(a)))))
        return word in T.aria ? T.aria[word] : roles.has(word) ? word : 'group';
    }
    for (const row of T.html) {
      if (!e.matches(row.css)) continue;
      if (row.role === null) return null;
      if (row.if === 'not_in_section' && e.parentElement?.closest('article, aside, main, nav, section')) return null;
      if (row.if === 'named' && !nameOf(e, row.role)) return null;
      if (row.if === 'outermost_editable' && e.parentElement?.isContentEditable) return null;
      return row.role;
    }
    return null;
  }

  const drawn = (e, part) => {         // the text that a style puts before or after
    const look = styleOf(e, part), c = look.content;
    if (!c || c[0] !== '"' || look.visibility !== 'visible' || look.display === 'none') return '';
    const alt = /^"(?:[^"\\]|\\.)*"\s*\/\s*"((?:[^"\\]|\\.)*)"/.exec(c);
    return alt ? alt[1] : c.replace(/^"|"$/g, '');
  };
  const inlineBox = e => /^(inline|contents|ruby)/.test(styleOf(e).display) && e.localName !== 'br';

  function contentOf(e, seen) {
    let out = drawn(e, '::before');
    for (const n of kids(e)) {
      if (n.nodeType === 3) out += n.data;
      else if (n.nodeType === 1 && !hidden(n)) {
        const part = nameOf(n, roleOf(n), seen, true);
        out += inlineBox(n) ? part : ` ${part} `;
      }
    }
    return out + drawn(e, '::after');
  }

  function nameOf(e, role, seen = new Set(), inside = false) {
    if (seen.has(e)) return '';
    seen.add(e);
    if (!seen.labelledby && e.hasAttribute('aria-labelledby')) {
      const from = e.getAttribute('aria-labelledby').split(/\s+/).filter(Boolean).map(i => e.getRootNode().getElementById(i)).filter(Boolean);
      const text = words(from.map(x => { const s = new Set(); s.labelledby = true; return x === e ? words(e.getAttribute('aria-label') || contentOf(e, s)) : nameOf(x, roleOf(x), s, true); }).join(' '));
      if (text) return text;
    }
    if (inside && e.matches('input:not([type=button], [type=submit], [type=reset], [type=checkbox], [type=radio], [type=password]), textarea')) return words(e.value);
    if (inside && e.localName === 'select') return words([...e.selectedOptions].map(o => o.label).join(' '));
    const label = words(e.getAttribute('aria-label'));
    if (label) return label;
    let native = '';
    if (e.matches('input[type=button], input[type=submit], input[type=reset]')) native = e.value || { submit: 'Submit', reset: 'Reset' }[e.type] || '';
    else if (e.matches('img, area, input[type=image]')) native = e.getAttribute('alt') || '';
    if (!native && e.labels?.length) native = [...e.labels].map(l => words(contentOf(l, new Set([...seen, e])))).join(' ');
    const child = { fieldset: 'legend', table: 'caption', figure: 'figcaption', svg: 'title' }[e.localName];
    if (child) { const c = [...e.children].find(x => x.localName === child); if (c) native = words(contentOf(c, seen)) || words(c.textContent); }
    if (/^(option|optgroup)$/.test(e.localName)) native = e.label || '';
    if (words(native)) return words(native);
    if (inside || contents.has(role)) { const text = words(contentOf(e, seen)); if (text) return text; }
    return words(e.getAttribute('title')) || words(e.getAttribute('placeholder'));
  }

  function statesOf(e) {
    const out = [];
    for (const state in T.states) { try { if (e.matches(T.states[state])) out.push(state); } catch { /* a selector this browser does not have */ } }
    return out;
  }

  /** What a field holds. Undefined when it has no value, null when it must not be read. */
  function valueOf(e, role) {
    if (e.matches(T.states.secure)) return null;
    if (e.localName === 'select') return [...e.selectedOptions].map(o => words(o.label)).join(', ');
    if (e.matches('input[type=file]')) return [...e.files].map(f => f.name).join(', ');
    if (e.matches('input:not([type=button], [type=submit], [type=reset], [type=image], [type=checkbox], [type=radio]), textarea, progress, meter')) return String(e.value);
    if (role === 'textbox' && e.isContentEditable) return e.innerText;
    return e.getAttribute('aria-valuetext') ?? e.getAttribute('aria-valuenow') ?? undefined;
  }

  // ------------------------------------------------------------------ refs: a number for an element, for as long as this document lives

  const numbers = new WeakMap(), elements = new Map();
  let next = 1;
  const refOf = e => {
    let n = numbers.get(e);
    if (!n) { numbers.set(e, n = next++); elements.set(n, new WeakRef(e)); }
    return 'e' + n;
  };
  const byRef = ref => { const e = elements.get(+String(ref).slice(1))?.deref(); return e?.isConnected ? e : null; };

  // ------------------------------------------------------------------ reading: the page as a tree of what a person sees

  const clip = (r, c) => { const x0 = Math.max(r.x0, c.x0), y0 = Math.max(r.y0, c.y0), x1 = Math.min(r.x1, c.x1), y1 = Math.min(r.y1, c.y1); return { x0, y0, x1, y1, empty: x1 - x0 < 1 || y1 - y0 < 1 }; };
  const boxOf = e => { const r = e.getBoundingClientRect(); return { x0: r.left, y0: r.top, x1: r.right, y1: r.bottom }; };
  const clickable = (e, style, above) => (style.cursor === 'pointer' && above !== 'pointer') || e.hasAttribute('onclick') || (e.hasAttribute('tabindex') && e.tabIndex >= 0);

  const hasControl = n => !!(n.e && n.role && (n.guessed || n.e.matches(CONTROL) || n.frame)) || (n.kids || []).some(hasControl);

  /**
   * Marks the fixed boxes that have something of the page behind them: words, a picture or what can be used. A side bar beside the page has nothing
   * behind it, and a low bar along the top, under which a page scrolls, is a part of every page.
   */
  function markFront(tree, fixed, screen) {
    for (const node of fixed) {
      const r = clip(node.box, screen), high = r.y1 - r.y0;
      if (r.empty || (r.x1 - r.x0) * high < T.frontPercent / 100 * screen.x1 * screen.y1 || (r.y0 <= 0 && high < screen.y1 / 4)) continue;
      let top = node.e.ownerDocument.elementFromPoint((r.x0 + r.x1) / 2, (r.y0 + r.y1) / 2);
      if (!top || !node.e.contains(top)) continue;             // it is itself behind something, or lets through what is pressed
      const behind = n => n !== node && !n.over && (n.sight && (n.text !== undefined || (n.e && n.role && (n.role === 'image' || n.e.matches(CONTROL)))) && !clip(n.box, r).empty || (n.kids || []).some(behind));
      if (behind(tree)) node.over = true;
    }
  }

  function read(root, screen) {
    const fixed = [];
    const walk = (e, from) => {
      if (/^(script|style|template|noscript|head|link|meta|title|source|track)$/.test(e.localName) || e.getAttribute('aria-hidden') === 'true') return null;
      const style = styleOf(e);
      if (style.display === 'none' || (style.contentVisibility === 'hidden')) return null;
      const shown = style.visibility === 'visible', faint = from.faint || style.opacity === '0';
      const box = boxOf(e), bare = style.display === 'contents';
      // What is out of a box that cuts or scrolls its contents is not in sight, wherever it would be drawn.
      const cut = style.position === 'fixed' ? screen : from.cut;
      const seen = bare ? { empty: true } : clip(box, cut);
      const inner = bare || (style.overflowX === 'visible' && style.overflowY === 'visible') || e === e.ownerDocument.documentElement || e === e.ownerDocument.body ? cut : clip(box, cut);
      let role = shown ? roleOf(e) : null, guessed = false;
      if (shown && !role && clickable(e, style, from.cursor)) { role = 'button'; guessed = true; }
      const node = { e, role, guessed, box, sight: shown && !seen.empty, block: !/^(inline|contents|ruby)/.test(style.display) || e.localName === 'br', pre: /^pre/.test(style.whiteSpace), kids: [] };
      if (role && !(faint && !e.matches(CONTROL))) { node.states = statesOf(e); node.name = nameOf(e, role); }
      else node.role = null;
      if (e.matches('iframe, frame')) { node.role = 'webarea'; node.name ||= ''; node.states ||= []; node.frame = true; return node; }
      if (/^(select|textarea|svg|math|canvas|video|audio|img|input|object|embed)$/.test(e.localName)) return node.role || node.kids.length ? node : null;
      // The words of a field's label are its name already.
      if (e.localName === 'label' && e.control && !e.querySelector('a[href], button') && !hidden(e.control) && words(e.textContent) && nameOf(e.control, roleOf(e.control)).includes(words(e.textContent)))
        return e.contains(e.control) ? walk(e.control, { cut: inner, faint, cursor: style.cursor }) : null;
      const pass = { cut: inner, faint, cursor: style.cursor };
      const before = drawn(e, '::before'), after = drawn(e, '::after');
      if (shown && !faint && words(before)) node.kids.push({ text: before, box, sight: node.sight });
      for (const k of kids(e)) {
        if (k.nodeType === 3) {
          if (!shown || faint) continue;
          if (!/\S/.test(k.data)) { if (k.data && node.kids.length) node.kids.push({ text: ' ', space: true }); continue; }
          let at = box, sight = node.sight;
          if (sight && box.y1 - box.y0 > 40 || bare) {     // a long text, or one among blocks: its own place
            const range = e.ownerDocument.createRange(); range.selectNodeContents(k); const r = range.getBoundingClientRect();
            at = { x0: r.left, y0: r.top, x1: r.right, y1: r.bottom }; sight = !clip(at, inner).empty;
          }
          node.kids.push({ text: k.data, box: at, sight, pre: node.pre });
        } else if (k.nodeType === 1) { const c = walk(k, pass); if (c) node.kids.push(c); }
      }
      if (shown && !faint && words(after)) node.kids.push({ text: after, box, sight: node.sight });
      // What only looks clickable and holds what really is, is a frame around it.
      if (guessed && node.role && node.kids.some(hasControl)) { node.role = null; node.guessed = false; }
      if (style.position === 'fixed' && node.sight) fixed.push(node);
      return node.role || node.kids.some(k => !k.space) ? node : null;
    };
    const tree = walk(root, { cut: screen, faint: false, cursor: 'auto' });
    if (tree) markFront(tree, fixed, screen);
    return tree;
  }

  // ------------------------------------------------------------------ writing: lines, each with its place

  const quote = s => '"' + (s.length > T.nameChars ? s.slice(0, T.nameChars).trimEnd() + '…' : s).replace(/"/g, "'") + '"';

  function write(tree) {
    const lines = [];
    const controls = n => (n.e && n.role && n.e.matches(CONTROL) ? 1 : 0) + (n.kids || []).reduce((s, k) => s + controls(k), 0);
    const say = n => {                 // one element, as the computer harness writes one
      const states = (n.states || []).filter(s => s !== 'secure');
      let value = valueOf(n.e, n.role);
      let out = refOf(n.e) + ' ' + n.role + (n.name ? ' ' + quote(n.name) : '') + (states.length ? ` [${states.join(', ')}]` : '');
      if (n.guessed) out += ' (looks clickable)';
      if (value === null) out += n.e.value ? ' (secret, filled in)' : ' (secret, empty)';
      else if (value !== undefined && n.role !== 'image') { value = words(value); out += ' = ' + quote(value); }
      if (n.e.localName === 'canvas') out += ' (drawn: only a screenshot shows it)';
      if (n.e.localName === 'select') out += ` (${n.e.options.length} options)`;
      return out;
    };

    // Text with links in it is one sentence, and stays one: A [web browser e12] is ...
    const whole = n => contents.has(n.role) || n.role === 'image' || n.role === 'math';
    const join = (a, b) => a.endsWith(']') && b.startsWith('[') ? a + ' ' + b : a + b;
    const wordsOnly = new Set(['text', 'term', 'note']);       // the words are enough, without saying what they are
    function inline(n, top) {          // the node as part of a line, or null when it needs lines of its own
      if (n.space) return ' ';
      if (n.text !== undefined) return n.pre && /\n\s*\S/.test(n.text.trim()) ? null : n.text.replace(/\s+/g, ' ');
      if (!top && n.block && n.e.localName !== 'br' && !n.role && n.kids.filter(k => !k.space).length > 1 && n.kids.some(k => k.block)) return null;
      if (n.role && !top && !fold.has(n.role)) {
        if (!inLine.has(n.role)) return null;
        if (!wordsOnly.has(n.role)) {
          const inner = n.kids.some(k => hasControl(k));
          if (inner || valueOf(n.e, n.role) !== undefined) return null;
          if (n.e.localName === 'canvas') return null;
          if (n.role === 'image') return n.name ? `[image ${quote(n.name)}]` : '';
          const states = n.states;
          return `[${n.role === 'link' ? '' : n.role + ' '}${n.name ? (n.role === 'link' ? cut(n.name) : quote(n.name)) + ' ' : ''}${refOf(n.e)}${states.length ? ' ' + states.join(', ') : ''}]`;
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
      if (blocks > 1 && n.kids.filter(k => k.block && k.e?.localName !== 'br').length > 1 && !top?.cells) return null;
      return out;
    }
    const cut = s => s.length > T.nameChars ? s.slice(0, T.nameChars).trimEnd() + '…' : s;
    const sight = n => n.sight || (n.kids || []).some(sight);
    const span = n => { let y0 = n.box?.y0 ?? Infinity, y1 = n.box?.y1 ?? -Infinity; if (!n.role) for (const k of n.kids || []) { const s = span(k); y0 = Math.min(y0, s[0]); y1 = Math.max(y1, s[1]); } return [y0, y1]; };
    const add = (depth, text, n, more) => { const [y0, y1] = span(n); lines.push({ depth, text, y0, y1, sight: sight(n), controls: controls(n), ...more }); };
    const away = l => l.y1 + window.scrollY <= 0;       // put above the page, for who comes by keyboard

    const front = [];
    function lay(n, depth) {
      if (n.space) return;
      if (n.over && !front.includes(n)) { front.push(n); return; }
      if (n.text !== undefined) { const t = n.pre ? n.text.replace(/\s+$/, '').replace(/^\n+/, '') : words(n.text); if (t) add(depth, n.pre && t.includes('\n') ? 'text:\n' + t : t, n); return; }
      const r = n.role;
      if (!r) return run(n.kids, depth);
      if (n.frame) return add(depth, say(n), n, { frame: refOf(n.e) });
      if (r === 'heading') {
        const level = +(n.e.getAttribute('aria-level') || n.e.localName[1]) || 2;
        add(depth, `${refOf(n.e)} heading ${quote(n.name || '')} = "${level}"`, n, { heading: level });
        for (const k of n.kids) inside(k, depth + 1);
        return;
      }
      if (r === 'row') {               // its cells in one line, when each fits in one
        const cells = n.kids.filter(k => !k.space), parts = [];
        for (const c of cells) { const p = c.e && /^(cell|columnheader|rowheader)$/.test(c.role) ? inline(c, { cell: true }) : inline(c, false); if (p === null) { parts.length = 0; break; } parts.push(words(p)); }
        if (parts.length && parts.some(Boolean)) return add(depth, (n.states.length ? `${refOf(n.e)} row [${n.states.join(', ')}]: ` : 'row: ') + parts.join(' | '), n);
        if (!parts.length) return run(n.kids, depth);
        return;
      }
      if (fold.has(r) || /^(text|cell|columnheader|rowheader|definition|term|status|note)$/.test(r)) {
        const text = inline(n, true);
        if (text !== null && (!n.name || r !== 'group')) {
          const t = words(text); if (!t) return;
          const mark = r === 'listitem' ? '- ' : r === 'columnheader' || r === 'rowheader' ? r + ' ' : r === 'status' ? refOf(n.e) + ' status: ' : '';
          return add(depth, mark + t, n);
        }
        if (!n.name || /^(listitem|cell|definition|term|paragraph|text)$/.test(r)) {
          if (r !== 'listitem') return run(n.kids, depth);
          const at = lines.length; run(n.kids, depth);         // the first line of an item has the mark, the others stand under it
          for (let i = at; i < lines.length; i++) if (i === at) lines[i].text = '- ' + lines[i].text; else lines[i].depth++;
          return;
        }
      }
      const states = n.states.length, nothing = !n.name && !states && valueOf(n.e, r) === undefined;
      if (nothing && r === 'image' && n.e.localName !== 'canvas') return;
      add(depth, say(n), n, { area: areas.has(r) });
      if (whole(n) || n.e.matches('input, select, textarea')) { for (const k of n.kids) inside(k, depth + 1); return; }
      run(n.kids, depth + 1);
    }

    /** In what has its name from its contents, only what can be used on its own. */
    function inside(n, depth) {
      if (n.e && n.role && (n.guessed || n.e.matches(CONTROL) || n.frame)) { if (!(n.guessed)) lay(n, depth); return; }
      for (const k of n.kids || []) inside(k, depth);
    }

    /** Neighbours that are words and links become one line. Links or buttons without a word between them, and all else, get their own. */
    function run(list, depth) {
      let text = '', from = [];
      const end = () => {
        const line = words(text), nodes = from;
        text = ''; from = [];
        if (!line) return;
        if (nodes.every(n => n.role && !wordsOnly.has(n.role))) { for (const n of nodes) lay(n, depth); return; }
        const places = nodes.map(span);
        lines.push({ depth, text: line, y0: Math.min(...places.map(p => p[0])), y1: Math.max(...places.map(p => p[1])), sight: nodes.some(sight), controls: nodes.reduce((s, n) => s + controls(n), 0) });
      };
      for (const n of list) {
        if (n.space) { text += ' '; continue; }
        const part = n.block ? null : inline(n, false);
        if (part === null) { end(); lay(n, depth); } else { text = join(text, part); from.push(n); }
      }
      end();
    }

    lay(tree, 0);
    // What lies over the page comes first: until it is gone, what is behind it cannot be used.
    for (let i = 0; i < front.length; i++) {
      const at = lines.length; lay(front[i], 1);
      const own = lines.splice(at); if (!own.length) continue;
      lines.unshift({ depth: 0, text: 'in front of the page:', y0: own[0].y0, y1: own.at(-1).y1, sight: true, controls: 0, first: true }, ...own);
    }
    return lines.filter(l => !away(l));
  }

  // ------------------------------------------------------------------ the view: what fits, and what was left out

  /**
   * What is in sight in full. The rest in full too when it all fits; otherwise its headings and areas, the nearest first, each with what is under it.
   * max: how many characters it may have.
   */
  function snapshot({ max, from }) {
    next = Math.max(next, from);       // numbers are given once in a conversation, whichever frame or page they are of
    const w = window, d = document, top = d.documentElement;
    const screen = { x0: 0, y0: 0, x1: w.innerWidth, y1: w.innerHeight };
    const info = { url: d.URL, title: words(d.title), state: d.readyState, status: performance.getEntriesByType('navigation')[0]?.responseStatus || 0, width: w.innerWidth, height: w.innerHeight,
                   x: Math.round(w.scrollX), y: Math.round(w.scrollY), pageHeight: Math.max(top?.scrollHeight || 0, d.body?.scrollHeight || 0), drawn: 0 };
    let root = d.body || top;
    const dialogs = [...d.querySelectorAll(T.states.modal)].filter(e => !hidden(e));
    if (dialogs.length) { root = dialogs.at(-1); info.behind = true; }
    const tree = root && read(root, screen), lines = tree ? write(tree) : [];
    for (const c of d.querySelectorAll('canvas')) { const r = clip(boxOf(c), screen); if (!r.empty) info.drawn = Math.max(info.drawn, Math.round((r.x1 - r.x0) * (r.y1 - r.y0) / (screen.x1 * screen.y1) * 100)); }
    const size = l => l.text.length + 2 * l.depth + 1, total = lines.reduce((s, l) => s + size(l), 0);
    info.characters = total; info.lines = lines.length;
    if (total > max) {
      let left = max; const keep = new Set();
      const take = l => { if (!keep.has(l) && left >= size(l)) { keep.add(l); left -= size(l); return true; } return keep.has(l); };
      for (const l of lines) if (l.sight) take(l);
      const mid = screen.y1 / 2, far = l => Math.abs((l.y0 + l.y1) / 2 - mid) / screen.y1;
      left = Math.min(left, Math.max(max / 3, left / 2));      // headings are not to fill what a page of text needs
      for (const l of lines.filter(l => l.heading || l.area).sort((a, b) => (a.heading || 2) - (b.heading || 2) || far(a) - far(b))) take(l);
      // What was left out is counted where it was.
      const out = []; let gap = null;
      const close = () => { if (gap) out.push({ depth: gap.depth, text: `… ${gap.lines} more ${gap.lines === 1 ? 'line' : 'lines'}${gap.controls ? `, ${gap.controls} to click or fill in` : ''}` }); gap = null; };
      for (const l of lines) { if (keep.has(l)) { close(); out.push(l); } else { gap ||= { depth: l.depth, lines: 0, controls: 0 }; gap.depth = Math.min(gap.depth, l.depth); gap.lines++; gap.controls += l.controls; } }
      close(); info.cut = true;
      info.text = out;
    } else info.text = lines;
    info.frames = info.text.flatMap((l, line) => l.frame ? [{ ref: l.frame, line }] : []);
    info.text = info.text.map(l => '  '.repeat(l.depth) + l.text.replace(/\n/g, '\n' + '  '.repeat(l.depth + 1)));
    info.next = next;
    return info;
  }

  const describe = e => { const r = hidden(e) ? 'hidden' : roleOf(e); return { role: r, name: r && r !== 'hidden' ? nameOf(e, r) : '', states: statesOf(e) }; };
  return { describe, snapshot, byRef };
}
