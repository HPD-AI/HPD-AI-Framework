// What a step needs to know of an element before and after it: whether it is what the agent was shown, where it can be pressed, what it holds, and whether anything
// came of it. A function of the reader's kit. It presses and types nothing: that the browser does, as a person's hand would.
(kit) => {
  const { T, words, letters, plain, tag, attr, has, is, prop, closest, styleOf, up, kids, parent, kind, shadow, inside, boxOf, hidden, roleOf, nameOf, statesOf, valueOf, refOf, byRef, CONTROL } = kit;
  const queryAll = (e, css) => [...Element.prototype.querySelectorAll.call(e, css)];
  const inDocument = css => [...document.querySelectorAll(css)];
  const visible = (e, o = { visibilityProperty: true }) => Element.prototype.checkVisibility.call(e, o);
  const text = Object.getOwnPropertyDescriptor(Node.prototype, 'textContent').get, raw = e => text.call(e) || '';
  const OTHERS = 'a[href], button, input:not([type=hidden]), select, textarea, summary, [role=button], [role=link], [role=checkbox], [role=switch], [role=tab], [role=menuitem], [role=option]';
  const DIRECT = 'input[type=date], input[type=time], input[type=datetime-local], input[type=month], input[type=week], input[type=color], input[type=range]';
  const T_MOVES = 1000;                // and no fewer than some looks: a busy machine draws few pictures
  const wait = ms => new Promise(done => setTimeout(done, ms));
  // A tab behind another may draw no pictures, so the clock ends it too.
  const frame = () => Promise.all([Promise.race([new Promise(done => requestAnimationFrame(() => done())), wait(60)]), wait(12)]);      // two can be told of one picture

  // ------------------------------------------------------------------ is it what the agent was shown

  const shown = new Map();             // by number: what it was when the agent last read of it
  const list = e => raw(e).slice(0, 600).toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(Boolean);
  /** The row, card or item it is in, and its like. A page that uses its rows again puts other words around the same button. */
  function itemOf(e) {
    let near = null; const own = words(raw(e));
    for (let p = up(e), n = 0; p && n < 8 && p !== document.body; p = up(p), n++) {
      const c = attr(p, 'class'), all = parent(p) ? [...parent(p).children] : [], like = all.length > 1 && all.length < 2000 ? all.filter(x => x !== p && tag(x) === tag(p) && attr(x, 'class') === c && x.childElementCount > 0) : [];
      if (/^(tr|li|article)$/.test(tag(p)) || /^(row|listitem|option|article|treeitem)$/.test(attr(p, 'role') || '')) return { p, like: all.filter(x => x !== p && tag(x) === tag(p)) };
      if (like.length && (c || like.some(x => x.childElementCount === p.childElementCount && queryAll(x, OTHERS).length === queryAll(p, OTHERS).length))) return { p, like };
      if (!near && words(raw(p)) !== own && raw(p).length < 400) near = { p, like: [] };
    }
    return near;
  }
  /** The words that tell it from the others: not those that most of them have. */
  function marks({ p, like }) {
    const some = like.slice(0, 20).map(x => new Set(list(x)));
    return [...new Set(list(p))].filter(w => some.filter(s => s.has(w)).length <= some.length / 2 || !some.length).slice(0, 40);
  }
  function identity(e, items = new Map()) {
    const item = itemOf(e); let w = null;
    if (item) { w = items.get(item.p); if (!w) items.set(item.p, w = marks(item)); }
    return { role: roleOf(e), name: nameOf(e, roleOf(e)), item: w };
  }
  /** The agent has been told of these. Only what it was told counts: of the rest it knows that there is more. */
  function told({ from, refs }) {
    kit.begin(from); const items = new Map();
    for (const r of refs) { const e = byRef(r); if (e) shown.set(+r.slice(1), identity(e, items)); }
    return { next: kit.next() };
  }
  /** What it is now when that is something else; undefined when it is the same. */
  function other(ref, e) {
    const was = shown.get(+ref.slice(1)); if (!was) return undefined;
    const now = identity(e), differs = was.role !== now.role || words(was.name) !== words(now.name);
    // Numbers and words that come and go in a row are no other row. What it begins with and most of the rest have to be there.
    const item = itemOf(e), all = item && new Set(list(item.p)), some = was.item || [], first = some.find(w => /\p{L}/u.test(w)) ?? some[0];
    const moved = some.length > 0 && (!all || !all.has(first) || some.filter(w => all.has(w)).length < some.length / 2);
    return differs || moved ? { ...brief(e), beside: moved && !differs && item ? plain(words(raw(item.p)).slice(0, 100)) : undefined } : undefined;
  }

  const clipped = s => s.length > 100 ? s.slice(0, 100).trimEnd() + '…' : s;
  const brief = e => { const r = roleOf(e); return { ref: refOf(e), role: r || undefined, name: plain(clipped(words(nameOf(e, r)))) || undefined, text: r && nameOf(e, r) ? undefined : plain(clipped(words(raw(e)))) || undefined }; };

  // ------------------------------------------------------------------ what it is and holds

  const editable = e => is(e, 'input, textarea') ? !is(e, '[type=checkbox], [type=radio], [type=button], [type=submit], [type=reset], [type=image], [type=file], [type=hidden]') : !!prop(e, 'isContentEditable');
  function kindOf(e) {
    const r = roleOf(e);
    if (is(e, 'input[type=checkbox], input[type=radio]') || /^(checkbox|radio|switch)$/.test(r) || /^menuitem(checkbox|radio)$/.test(attr(e, 'role') || '')) return 'check';
    if (tag(e) === 'select') return 'select';
    if (is(e, 'input[type=file]')) return 'file';
    if (is(e, DIRECT)) return prop(e, 'readOnly') ? 'readonly' : 'direct';
    if (editable(e)) return prop(e, 'readOnly') ? 'readonly' : 'text';
    if (r === 'combobox' || r === 'listbox' || /^(listbox|true)$/.test(attr(e, 'aria-haspopup') || '')) return 'list';
    return 'other';
  }
  const off = e => is(e, ':disabled') || is(e, 'option, optgroup') && !!closest(e, ':disabled');
  /** As the page holds it, line ends included; null when nobody may read it. */
  function holds(e) {
    if (valueOf(e, roleOf(e)) === null) return null;
    if (is(e, 'input, textarea')) return e.value;
    if (prop(e, 'isContentEditable')) return e.innerText.replace(/\u00a0/g, ' ').replace(/\n$/, '');
    return valueOf(e, roleOf(e)) ?? '';
  }
  const about = e => ({ ...brief(e), kind: kindOf(e), states: statesOf(e).filter(s => s !== 'secure'), secret: holds(e) === null || undefined, value: is(e, 'input[type=file]') ? [...e.files].map(f => f.name).join(', ') : holds(e) ?? undefined,
    line: tag(e) === 'input' || undefined, refused: is(e, ':invalid') && is(e, 'input, select, textarea') ? words(e.validationMessage) || undefined : undefined,
    radio: is(e, 'input[type=radio]') || attr(e, 'role') === 'radio' || undefined, multiple: tag(e) === 'select' && e.multiple || attr(e, 'aria-multiselectable') === 'true' || undefined });

  // ------------------------------------------------------------------ where it can be pressed

  const at = (x, y) => { let t = document.elementFromPoint(x, y); while (t && shadow(t)) { const i = shadow(t).elementFromPoint(x, y); if (!i || i === t) break; t = i; } return t; };
  const within = e => { let b = { x0: 0, y0: 0, x1: innerWidth, y1: innerHeight }; for (let p = up(e); p; p = up(p)) { const s = styleOf(p); if (p !== document.body && p !== document.documentElement && (s.overflowX !== 'visible' || s.overflowY !== 'visible')) b = kit.clip(boxOf(p), b); if (s.position === 'fixed') break; } return b; };
  /** Its pieces that are in sight, the largest first: the middle of a link that goes over two lines can miss it. */
  function pieces(e) {
    const b = within(e); let all = [...Element.prototype.getClientRects.call(e)].map(r => ({ x0: r.left, y0: r.top, x1: r.right, y1: r.bottom }));
    if (!all.some(r => r.x1 > r.x0 || r.y1 > r.y0)) all = queryAll(e, '*').slice(0, 50).flatMap(k => [...Element.prototype.getClientRects.call(k)]).map(r => ({ x0: r.left, y0: r.top, x1: r.right, y1: r.bottom }));
    return all.map(r => kit.clip(r, b)).filter(r => r.x1 >= r.x0 && r.y1 >= r.y0 && (r.x1 > r.x0 || r.y1 > r.y0)).sort((p, q) => (q.x1 - q.x0) * (q.y1 - q.y0) - (p.x1 - p.x0) * (p.y1 - p.y0));
  }
  const ofLabel = (e, hit) => (prop(e, 'labels') ? [...e.labels] : []).some(l => inside(l, hit));

  /** Whether a press there is a press on it, and on nothing else that is in it. */
  function mine(e, t, hit) {
    if (!hit) return false;
    if (!(inside(t, hit) || inside(e, hit) || ofLabel(e, hit))) return inside(hit, t) && !is(t, OTHERS) && !kit.clickable(t, styleOf(t), '');      // words in a box that takes their press
    // Something in it that does a thing of its own: a cross on a card.
    for (let p = hit; p && p !== e && p !== t && (inside(t, p) || inside(e, p)); p = up(p)) if (!is(p, 'label') && (has(p, 'onclick') || styleOf(p).cursor === 'pointer' && up(p) && styleOf(up(p)).cursor !== 'pointer')) return false;
    const c = closest(hit, OTHERS);
    return !c || c === e || c === t || !inside(t, c) && !inside(e, c) && !ofLabel(e, c) || inside(c, e);
  }

  /** A box that the page draws itself lies there clear as glass or not at all: a person presses its label. */
  function pressed(e) {
    if (!is(e, 'input[type=checkbox], input[type=radio], input[type=file]')) return e;
    const r = boxOf(e), seen = visible(e) && r.x1 - r.x0 > 2 && r.y1 - r.y0 > 2;
    if (seen) return e;
    return [...e.labels || []].find(l => { const b = boxOf(l); return visible(l) && b.x1 - b.x0 > 2 && b.y1 - b.y0 > 2; }) || closest(e, 'button, [role=button]') || e;
  }

  function cover(hit, t) {
    let layer = hit; for (let p = up(hit); p && !inside(p, t); p = up(p)) layer = p;
    const first = queryAll(layer, 'button, a[href], [role=button], input[type=submit]').filter(b => visible(b) && words(nameOf(b, roleOf(b)))).slice(0, 5).map(brief);
    return [...first, ...(first.some(f => f.ref === refOf(hit)) ? [] : [brief(closest(hit, OTHERS) || layer)])];
  }

  /**
   * Brings it into sight, waits until it stands still, and gives a point where a press reaches it. hover: a disabled one will do, and one that is in it may be hit.
   * Otherwise why not: gone, other, disabled, hidden, moving, covered.
   */
  function same({ from, on }) { kit.begin(from); const e = byRef(on), now = e && other(on, e); return { ...(!e ? { no: 'gone' } : now ? { no: 'other', things: [now] } : {}), next: kit.next() }; }

  async function ready({ from, on, hover, strict }) {
    kit.begin(from);
    const answer = x => ({ ...x, next: kit.next() }), e = byRef(on);
    if (!e) return answer({ no: 'gone' });
    if (strict) { const now = other(on, e); if (now) return answer({ no: 'other', things: [now] }); }
    const what = about(e);
    if (!hover && off(e)) return answer({ no: 'disabled', what });
    if (is(e, 'option')) return answer({ no: 'option', what });
    const t = pressed(e);
    if (hidden(t) && !visible(t) || !visible(t)) return answer({ no: 'hidden', what });
    let last = null;
    for (const block of ['nearest', 'center']) {
      const b = boxOf(t), w = within(t);
      if (block === 'center' || b.y0 < w.y0 || b.y1 > w.y1 || b.x0 < w.x0 || b.x1 > w.x1) Element.prototype.scrollIntoView.call(t, { block: 'center', inline: 'center', behavior: 'instant' });
      let was = boxOf(t), still = 0;
      for (let n = 0, end = performance.now() + T_MOVES; still < 2; n++) {
        await frame();
        if (!t.isConnected) return answer({ no: 'gone' });
        const is = boxOf(t), far = Math.max(Math.abs(is.x0 + is.x1 - was.x0 - was.x1), Math.abs(is.y0 + is.y1 - was.y0 - was.y1)) / 2;
        const moved = far > Math.max(0.5, Math.min(is.x1 - is.x0, is.y1 - is.y0) / 10);      // one that only beats a little stays where it is
        still = moved ? 0 : still + 1; was = is;
        if (moved && n > 15 && performance.now() > end) return answer({ no: 'moving', what });
      }
      const all = pieces(t);
      if (!all.length) { if (block === 'center') return answer({ no: 'hidden', what }); continue; }
      for (const r of all.slice(0, 4)) for (const [u, v] of [[0.5, 0.5], [0.25, 0.5], [0.75, 0.5], [0.5, 0.25], [0.5, 0.75], [0.1, 0.5], [0.9, 0.5], [0.1, 0.1], [0.9, 0.9]]) {
        const x = Math.min(r.x0 + (r.x1 - r.x0) * u, innerWidth - 1), y = Math.min(r.y0 + (r.y1 - r.y0) * v, innerHeight - 1), hit = at(x, y);
        if (mine(e, t, hit) || hover && hit && (inside(t, hit) || inside(hit, t))) return answer({ x, y, what });
        if (hit) last ||= hit;
      }
      last = last && !inside(last, t) ? last : null;
    }
    return answer({ no: last ? 'covered' : 'hidden', what, things: last ? cover(last, t) : undefined });
  }

  // Whether it is drawn elsewhere than it is laid out. Firefox presses where a frame is laid out.
  const shiftsIt = e => { for (let p = e; p; p = up(p)) { const s = styleOf(p); if (s.transform !== 'none' || s.translate !== 'none' || s.scale !== 'none' || s.rotate !== 'none') return true; } return false; };
  /** A point in the frame that an element holds, as one in this page; whether it is the frame that is there. */
  async function through({ from, on, x, y }) {
    kit.begin(from);
    const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const shifted = shiftsIt(e), place = () => {
      const r = boxOf(e), s = styleOf(e), sx = (r.x1 - r.x0) / (e.offsetWidth || 1), sy = (r.y1 - r.y0) / (e.offsetHeight || 1);
      return { x: r.x0 + (e.clientLeft + parseFloat(s.paddingLeft) + x) * sx, y: r.y0 + (e.clientTop + parseFloat(s.paddingTop) + y) * sy, scaled: shifted || Math.abs(sx - 1) > 0.01 || Math.abs(sy - 1) > 0.01 };
    };
    let p = place();
    for (let n = 0, end = performance.now() + T_MOVES; ; n++) {       // the frame itself can be on its way
      const was = p; await frame(); p = place();
      if (Math.abs(p.x - was.x) + Math.abs(p.y - was.y) <= 1) break;
      if (n > 15 && performance.now() > end) return { no: 'moving', next: kit.next() };
    }
    if (p.x < 0 || p.y < 0 || p.x >= innerWidth || p.y >= innerHeight) { Element.prototype.scrollIntoView.call(e, { block: 'center', inline: 'center', behavior: 'instant' }); p = place(); }
    const hit = at(p.x, p.y);
    return hit && inside(e, hit) ? { ...p, next: kit.next() } : { no: hit ? 'covered' : 'hidden', things: hit ? cover(hit, e) : undefined, next: kit.next() };
  }

  /** What is at a point of the page, for a press that names no thing. */
  function under({ from, x, y }) { kit.begin(from); const hit = at(x, y); return { ...(hit ? (is(hit, 'iframe, frame') ? { frame: refOf(hit) } : { what: about(closest(hit, OTHERS) || hit) }) : {}), next: kit.next() }; }

  // ------------------------------------------------------------------ on guard while the browser presses and types

  // The pointer's own arrival can open something under it, and a page can change between the look and the press. So what is really hit is looked at once more in the press itself, before
  // the page hears of it, and stopped when it is something else.
  let pressing = null, typing = null;
  const targetOf = ev => ev.composedPath()[0];
  const stop = ev => { ev.preventDefault(); ev.stopImmediatePropagation(); };
  for (const type of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click', 'auxclick', 'dblclick', 'contextmenu'])
    window.addEventListener(type, ev => {
      if (!pressing || !ev.isTrusted || performance.now() - pressing.at > 5000) return;
      if (type === 'pointerdown' || type === 'mousedown') { const hit = targetOf(ev); pressing.ok = kind(hit) === 1 && mine(pressing.e, pressing.t, hit); if (!pressing.ok) pressing.missed ||= hit; else pressing.hit = true; }
      if (!pressing.ok) stop(ev);
    }, true);
  /** Whether the point still is on the thing now that the pointer is there. From here on a press goes nowhere else. */
  async function arm({ from, on, x, y }) {
    kit.begin(from); await frame();
    const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const t = pressed(e), hit = at(x, y);
    if (!hit || !mine(e, t, hit)) return { no: hit ? 'covered' : 'hidden', what: about(e), things: hit && !inside(hit, t) ? cover(hit, t) : undefined, next: kit.next() };
    pressing = { e, t, ok: false, missed: null, hit: false, at: performance.now() };
    return { next: kit.next() };
  }
  /** What the press came upon instead, when nothing of it reached the thing. */
  function disarm({ from }) { kit.begin(from); const p = pressing; pressing = null; return { missed: p && p.missed && !p.hit ? [brief(closest(p.missed, OTHERS) || p.missed)] : undefined, next: kit.next() }; }

  /** Some codes are typed into a row of small fields, each of which hands the keyboard to the next. */
  const goesOn = (e, t) => is(e, 'input') && is(t, 'input') && e.maxLength > 0 && e.value.length >= e.maxLength && t.maxLength > 0 && t.maxLength <= e.maxLength && editable(t);
  for (const type of ['keydown', 'keypress', 'beforeinput'])
    window.addEventListener(type, ev => {
      if (!typing || !ev.isTrusted || performance.now() - typing.at > 30000) return;
      const t = targetOf(ev);
      if (t === typing.e || inside(typing.e, t) || inside(t, typing.e) && prop(t, 'isContentEditable')) return;
      if (goesOn(typing.e, t)) { typing.e = t; return; }
      typing.strayed ||= t; stop(ev);
    }, true);
  function types({ from, on }) { kit.begin(from); typing = { e: byRef(on), strayed: null, at: performance.now() }; return { at: location.href, next: kit.next() }; }
  /** Whether what has the keyboard is for something that is a person's own: a password, a code, a card. */
  function theirs({ from }) { kit.begin(from); const e = active(); return { theirs: !!e && (holds(e) === null || is(e, '[autocomplete~="one-time-code" i], [autocomplete*="password" i], [autocomplete*="cc-" i]')), next: kit.next() }; }
  /** What the site has stored here. A page without a site of its own has nothing, and may not ask. */
  function stored({ from }) {
    kit.begin(from); const out = { next: kit.next() };
    try { if (/^https?:/.test(location.protocol)) { const items = {}; for (let i = 0; i < localStorage.length; i++) { const k = localStorage.key(i); items[k] = localStorage.getItem(k); } out.site = location.origin; out.items = items; } } catch { /* it is not allowed */ }
    return out;
  }
  function store({ from, site, items }) { kit.begin(from); if (location.origin === site) for (const [k, v] of Object.entries(items)) localStorage.setItem(k, v); return { next: kit.next() }; }
  /** Where the document is, as the browser has it: a page cannot change what its own world is told here. */
  function here({ from }) { kit.begin(from); return { at: location.href, next: kit.next() }; }
  /** Where the keys went when the page gave the keyboard to something else: they were stopped there. */
  function typed({ from }) { kit.begin(from); const p = typing; typing = null; return { what: p?.strayed ? about(p.strayed) : undefined, last: p?.e ? refOf(p.e) : undefined, next: kit.next() }; }

  // ------------------------------------------------------------------ the keyboard

  const active = () => { let e = document.activeElement; while (e && shadow(e)?.activeElement) e = shadow(e).activeElement; return e && e !== document.body && e !== document.documentElement ? e : null; };
  const host = e => { let p = e; while (up(p) && prop(up(p), 'isContentEditable')) p = up(p); return p; };      // an editor has the keyboard as a whole
  /** What has it now. frame: it is in there. */
  function keyboard({ from }) {
    kit.begin(from); const e = active();
    return { ...(!e ? {} : is(e, 'iframe, frame') ? { frame: refOf(e) } : { what: about(e), takes: editable(e) && !prop(e, 'readOnly') }), next: kit.next() };
  }
  /** Gives it the keyboard, and the place its text goes to: in place of what is there (all), or after it. */
  function focus({ from, on, all, place }) {
    kit.begin(from);
    const e = on ? byRef(on) : active(); if (!e) return { no: 'gone', next: kit.next() };
    if (on && active() !== e) { HTMLElement.prototype.focus.call(e, { preventScroll: true }); if (active() !== e && prop(e, 'isContentEditable')) HTMLElement.prototype.focus.call(host(e), { preventScroll: true }); }
    const now = active(); let placed = true;
    if (place !== false && now) {
      if (is(now, 'input, textarea')) { try { if (all) now.select(); else now.setSelectionRange(now.value.length, now.value.length); } catch { /* a field of numbers or mail has no places; all can be chosen */ if (all) now.select(); else placed = now.value === ''; } }
      else if (prop(now, 'isContentEditable')) { const r = document.createRange(), s = getSelection(); r.selectNodeContents(prop(e, 'isContentEditable') && inside(now, e) ? e : now); if (!all) r.collapse(false); s.removeAllRanges(); s.addRange(r); }
    }
    return { what: now ? about(now) : undefined, same: !!now && (now === e || inside(now, e) || inside(e, now)), takes: !!now && editable(now) && !prop(now, 'readOnly'), placed, frame: now && is(now, 'iframe, frame') ? refOf(now) : undefined, next: kit.next() };
  }

  // ------------------------------------------------------------------ fields

  /** What it is and holds, and whether that is this. The page may write it its own way. */
  function held({ from, on, wanted }) {
    kit.begin(from); const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const now = is(e, 'input, textarea') ? e.value : holds(e), one = s => String(s).replace(/\r\n?/g, '\n');
    return { what: about(e), same: wanted === undefined || wanted === null ? undefined : one(now) === one(wanted), length: String(now ?? '').length, next: kit.next() };
  }

  const tell = (e, ...names) => { for (const n of names) e.dispatchEvent(n === 'input' ? new InputEvent(n, { bubbles: true, composed: true }) : new Event(n, { bubbles: true, composed: true })); };
  const FORM = { date: '2027-03-14', time: '18:30', 'datetime-local': '2027-03-14T18:30', month: '2027-03', week: '2027-W11', color: '#ff8800', range: '50' };
  /** Fields that show no text to type over. What they do not take is tried and put back before anybody hears of it. */
  function set({ from, on, value }) {
    kit.begin(from); const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const own = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value'), was = e.value;
    own.set.call(e, value);
    const now = e.value, wrong = now !== value && !(e.type === 'color' && now.toLowerCase() === value.toLowerCase()) && !(e.type === 'range' && +now === +value) && !(/^(time|datetime-local)$/.test(e.type) && now.startsWith(value.slice(0, 5)) && now !== '');
    const outside = value !== '' && (e.validity.rangeUnderflow || e.validity.rangeOverflow);
    if (wrong || outside) { own.set.call(e, was); return { no: 'value', form: FORM[e.type], range: outside || e.type === 'range' ? [e.min, e.max].map(s => s || '…').join(' to ') : undefined, next: kit.next() }; }
    if (now !== was) tell(e, 'input', 'change');
    return { what: about(e), next: kit.next() };
  }

  const plainly = s => letters(s);
  /** Which of these somebody means by these words: the whole of one, or the only one that begins with them or has them. */
  function meant(all, wanted) {
    const key = plainly(wanted), by = [o => words(o.label) === words(wanted), o => o.value === wanted, o => key && plainly(o.label) === key, o => key && plainly(o.label).startsWith(key), o => key && plainly(o.label).includes(key)];
    for (const fits of by) { const f = all.filter(fits); if (f.length === 1) return { one: f[0] }; if (f.length > 1) return { several: f }; }
    return {};
  }
  const names = all => all.slice(0, 30).map(o => plain(clipped(words(o.label))) + (o.off ? ' (disabled)' : ''));
  /** Chooses in the browser's own list, whose window is no part of the page and is never opened. */
  function choose({ from, on, values }) {
    kit.begin(from); const e = byRef(on); if (!e) return { no: 'gone', next: kit.next() };
    const all = [...e.options].map(o => ({ o, label: o.label, value: o.value, off: off(o) })), no = (why, more) => ({ no: why, options: names(more || all), count: all.length, next: kit.next() });
    if (values.length > 1 && !e.multiple) return no('single');
    const found = [];
    for (const v of values) { const m = meant(all, v); if (m.several) return no('several', m.several); if (!m.one) return { ...no('option'), wanted: v }; if (m.one.off) return { ...no('off'), wanted: v }; found.push(m.one.o); }
    const before = [...e.selectedOptions];
    if (e.multiple) for (const o of e.options) o.selected = found.includes(o); else found[0].selected = true;
    const now = [...e.selectedOptions];
    if (before.length !== now.length || before.some(o => !now.includes(o))) tell(e, 'input', 'change');
    return { what: about(e), already: before.length === now.length && before.every(o => now.includes(o)) || undefined, next: kit.next() };
  }

  const popup = e => { for (const a of ['aria-controls', 'aria-owns']) for (const id of (attr(e, a) || '').split(/\s+/).filter(Boolean)) { const p = e.getRootNode().getElementById?.(id) || document.getElementById(id); if (p && visible(p)) return p; } return null; };
  const LISTS = '[role=listbox], [role=menu], [role=tree], [role=grid], datalist, ul, ol';
  let before = new Set();              // the lists that were there when the step began
  const openLists = () => inDocument('[role=listbox], [role=menu]').filter(l => visible(l));
  function lists({ from }) { kit.begin(from); before = new Set(openLists()); return { next: kit.next() }; }
  /** The list that belongs to a field or button and is open, with what can be chosen in it. One that was open before is somebody else's. */
  function listed({ from, on, wanted }) {
    kit.begin(from); const e = on ? byRef(on) : active(); if (!e) return { no: 'gone', next: kit.next() };
    const own = roleOf(e) === 'listbox' ? e : popup(e), open = [own, ...inDocument('[role=listbox], [role=menu]').filter(l => !before.has(l))].find(l => l && visible(l, { visibilityProperty: true, opacityProperty: true }) && boxOf(l).y1 > boxOf(l).y0);
    const all = open ? queryAll(open, '[role=option], [role=menuitem], [role=menuitemradio], [role=treeitem]').filter(o => visible(o)) : [], some = all.length ? all : open ? queryAll(open, 'li').filter(o => visible(o)) : [];
    const list_ = some.map(o => ({ o, label: nameOf(o, roleOf(o)) || words(raw(o)), value: attr(o, 'data-value') || '', off: attr(o, 'aria-disabled') === 'true' }));
    const m = wanted === undefined || wanted === null ? {} : meant(list_, wanted), tell = o => ({ ref: refOf(o.o), role: roleOf(o.o) || undefined, name: plain(clipped(words(o.label))) });
    return { open: !!open, count: list_.length, options: names(list_), things: (m.several || list_).slice(0, 10).map(tell), chosen: list_.filter(o => attr(o.o, 'aria-selected') === 'true').map(tell), one: m.one ? { ...tell(m.one), off: m.one.off, chosen: attr(m.one.o, 'aria-selected') === 'true' } : undefined, several: !!m.several, multi: !!open && attr(open, 'aria-multiselectable') === 'true', expanded: attr(e, 'aria-expanded') === 'true', next: kit.next() };
  }

  // ------------------------------------------------------------------ did anything come of it

  // What changed by itself, with how often and when: an element's own words, its attributes, and the kinds of things that come and go in it.
  const touched = new Map(), born = performance.now();
  let acting = false, mark_ = null, lastChange = performance.now();
  const roots = new WeakSet();
  const sign = e => tag(e) + '.' + (attr(e, 'class') || '');
  function* what(m) {
    const e = kind(m.target) === 1 ? m.target : m.target.parentElement || m.target.host;
    if (!e) return;
    if (m.type === 'attributes') { if (attr(e, m.attributeName) !== m.oldValue) yield { e, as: 'attr' }; return; }      // written again as it was
    const nodes = m.type === 'childList' ? [...m.addedNodes, ...m.removedNodes] : [];
    const signs = new Set(nodes.filter(n => kind(n) === 1).map(sign));
    if (!signs.size) yield { e, as: 'text' }; else for (const s of signs) yield { e, as: 'churn', s };
  }
  const isLoud = (loud, c) => {
    if (c.as === 'churn' ? loud.churn.get(c.e)?.has(c.s) : loud[c.as].has(c.e)) return true;
    for (let p = c.e, o = up(p); o; p = o, o = up(o)) if (loud.churn.get(o)?.has(sign(p))) return true;
    return false;
  };
  function take(all) {
    const now = performance.now();
    if (acting && now - mark_.at > 60000) acting = false;      // nobody came back for it
    for (const m of all) for (const c of what(m)) {
      if (acting) { if (mark_.changed.length < 5000) mark_.changed.push(c); if (!isLoud(mark_.loud, c)) lastChange = now; continue; }
      let t = touched.get(c.e); if (!t) touched.set(c.e, t = { text: null, attr: null, churn: new Map() });
      const n = c.as === 'churn' ? t.churn.get(c.s) || { n: 0, at: 0 } : t[c.as] || { n: 0, at: 0 };
      if (now - n.at > 200) n.n++; n.at = now; if (c.as === 'churn') t.churn.set(c.s, n); else t[c.as] = n;
      lastChange = now;
    }
    if (touched.size > 2000) for (const e of touched.keys()) { if (!e.isConnected || touched.size > 5000) touched.delete(e); }
  }
  const observer = new MutationObserver(take);
  function loudNow() {
    const now = performance.now(), is_ = n => n && n.n > 1 && now - n.at < 5000, loud = { text: new Set(), attr: new Set(), churn: new Map() };
    for (const [e, t] of touched) { if (is_(t.text)) loud.text.add(e); if (is_(t.attr)) loud.attr.add(e); const s = [...t.churn].filter(([, n]) => is_(n)).map(([s]) => s); if (s.length) loud.churn.set(e, new Set(s)); }
    return loud;
  }
  const follow = root => { if (!roots.has(root)) { roots.add(root); observer.observe(root, { subtree: true, childList: true, attributes: true, attributeOldValue: true, characterData: true }); } };
  const followAll = () => { follow(document); for (const e of document.querySelectorAll('*')) if (shadow(e)) follow(shadow(e)); };
  followAll();

  /** What can be read and how things stand, without what moves by itself. */
  function print(loud) {
    const out = [];
    (function walk(e) {
      if (/^(script|style|template|noscript|head|link|meta)$/.test(tag(e)) || !visible(e, { visibilityProperty: true, opacityProperty: true })) return;
      if (is(e, CONTROL) || has(e, 'role')) out.push('#' + tag(e) + statesOf(e).filter(s => s !== 'focused').join() + '=' + (is(e, 'input, select, textarea') ? (valueOf(e, '') === null ? String(e.value).length : valueOf(e, '')) : ''));
      else if (is(e, 'img, canvas, video, iframe')) out.push('#' + tag(e) + (e.currentSrc || e.src || ''));
      const gone = loud.churn.get(e), quiet = !loud.text.has(e);
      for (const k of kids(e)) if (kind(k) === 3) { const w = quiet && words(k.data); if (w) out.push(w); } else if (kind(k) === 1 && !gone?.has(sign(k))) walk(k);
    })(document.body || document.documentElement);
    return out;
  }
  const differ = (a, b) => { const n = new Map(); for (const x of a) n.set(x, (n.get(x) || 0) + 1); let d = 0; const more = []; for (const x of b) { const c = n.get(x) || 0; if (c) n.set(x, c - 1); else { d++; more.push(x); } } for (const c of n.values()) d += c; return { d, more }; };

  /** From here on is what comes of the step. What changed again and again before by itself does not count. */
  function mark({ from }) {
    kit.begin(from); take(observer.takeRecords()); followAll(); pressing = typing = null; before = new Set(openLists());
    const now = performance.now(), loud = loudNow();
    mark_ = { at: now, known: now - born > 2500, changed: [], loud, print: print(loud), y: scrollY, x: scrollX, url: document.URL, active: active() };
    acting = true; lastChange = now;
    return { next: kit.next() };
  }

  /** How long the page has stood still since the step, in ms, and whether it is there. */
  // Not before a timer has come: Firefox answers while a dialog of the page holds its script, and has not always told of the dialog by then. Its timers stand still.
  const quiet = async () => { await new Promise(done => setTimeout(done, 0)); take(observer.takeRecords()); return { quiet: Math.round(performance.now() - lastChange), loading: document.readyState === 'loading', state: document.readyState, next: kit.next() }; };

  /**
   * What came of it. words: how much that can be read is different. looks: how many elements changed without that. On a page that is new, what ticks slowly is told apart by looking on for a
   * little more than a second: a clock. Later it is known, and one that begins with the step came of it.
   */
  async function after({ from, on }) {
    kit.begin(from);
    if (!mark_) return { fresh: true, next: kit.next() };
    take(observer.takeRecords());
    const m = mark_, e = on ? byRef(on) : null, near = x => e && (inside(x, e) || inside(e, x));
    let d = differ(m.print, print(m.loud)).d, looks = m.changed.filter(c => c.e.isConnected && !isLoud(m.loud, c));
    if (!m.known && looks.length && looks.length <= 8 && d <= 6 && !looks.some(c => near(c.e))) {
      m.changed = []; await wait(1150); take(observer.takeRecords());
      if (looks.every(x => m.changed.some(c => c.e === x.e && c.as === x.as && c.s === x.s))) { d = 0; looks = []; }
    }
    return { words: d, looks: new Set(looks.map(c => c.e)).size, moved: Math.abs(scrollY - m.y) > 1 || Math.abs(scrollX - m.x) > 1, url: document.URL !== m.url, focus: active() !== m.active, next: kit.next() };
  }
  const done = () => { acting = false; return { next: kit.next() }; };

  return { told, same, arm, disarm, types, typed, here, stored, store, theirs, lists, ready, through, under, keyboard, focus, held, set, choose, listed, mark, quiet, after, done };
}
