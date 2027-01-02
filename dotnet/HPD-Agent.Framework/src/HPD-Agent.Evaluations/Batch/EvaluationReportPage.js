(() => {
  const root = document.documentElement;
  const key = 'hpd-studio-appearance';
  const dark = matchMedia('(prefers-color-scheme: dark)');
  const choice = document.querySelector('[data-appearance]');
  let saved = null;
  try { saved = localStorage.getItem(key); } catch { /* A file may have no storage. */ }
  if (saved === 'light' || saved === 'dark') choice.value = saved;
  const paint = () => { root.dataset.theme = choice.value === 'system' ? (dark.matches ? 'dark' : 'light') : choice.value; };
  choice.addEventListener('change', () => {
    try { localStorage.setItem(key, choice.value); } catch { /* It holds for this visit. */ }
    paint();
  });
  dark.addEventListener('change', paint);
  paint();
  for (const part of document.querySelectorAll('[data-needs-script]')) part.hidden = false;

  const cases = [...document.querySelectorAll('[data-case]')];
  const search = document.querySelector('[data-search]');
  const shows = [...document.querySelectorAll('[data-show]')];
  if (!search) return;
  const filter = () => {
    const words = search.value.trim().toLowerCase();
    const which = shows.find(button => button.getAttribute('aria-pressed') === 'true').dataset.show;
    let left = 0;
    for (const one of cases) {
      one.hidden = (which !== '' && one.dataset[which] !== 'true') || (words !== '' && !one.textContent.toLowerCase().includes(words));
      if (!one.hidden) left++;
    }
    document.querySelector('[data-cases]').hidden = left === 0;
    document.querySelector('[data-none]').hidden = left > 0;
  };
  search.addEventListener('input', filter);
  for (const button of shows) button.addEventListener('click', () => {
    for (const other of shows) other.setAttribute('aria-pressed', String(other === button));
    filter();
  });
  document.querySelector('[data-close-all]').addEventListener('click', () => { for (const one of cases) one.open = false; });

  const open = id => {
    const one = document.getElementById(id);
    if (!one || !cases.includes(one)) return;
    if (one.hidden) { search.value = ''; shows[0].click(); }
    one.open = true;
    one.scrollIntoView();
  };
  for (const link of document.querySelectorAll('[data-open-case]')) link.addEventListener('click', () => open(link.hash.slice(1)));
  if (location.hash) open(location.hash.slice(1));
})();
