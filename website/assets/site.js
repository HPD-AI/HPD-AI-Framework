(() => {
  document.documentElement.classList.add('js-ready');
  const menu = document.querySelector('.menu-toggle');
  const links = document.querySelector('#main-nav');
  if (menu && links) {
    const close = () => {menu.setAttribute('aria-expanded','false');menu.setAttribute('aria-label','Open navigation');links.classList.remove('is-open');};
    menu.addEventListener('click', () => {
      const open = menu.getAttribute('aria-expanded') !== 'true';
      menu.setAttribute('aria-expanded',String(open));
      menu.setAttribute('aria-label',open?'Close navigation':'Open navigation');
      links.classList.toggle('is-open',open);
    });
    links.addEventListener('click',e=>{if(e.target.closest('a'))close();});
    document.addEventListener('keydown',e=>{if(e.key==='Escape')close();});
    window.addEventListener('resize',()=>{if(window.innerWidth>760)close();});
  }
  const assembly = document.querySelector('.composition');
  if(assembly){
    if(!('IntersectionObserver' in window) || window.matchMedia('(prefers-reduced-motion:reduce)').matches) assembly.classList.add('is-in-view');
    else {
      const io = new IntersectionObserver(entries=>{
        for(const e of entries)if(e.isIntersecting){assembly.classList.add('is-in-view');io.disconnect();break;}
      },{threshold:.33});
      io.observe(assembly);
    }
  }
  const search = document.querySelector('#search-frameworks');
  if(search){
    const rows=[...document.querySelectorAll('.directory-row')];
    const groups=[...document.querySelectorAll('.directory-group')];
    const empty=document.querySelector('.search-empty');
    const run=()=>{
      const q=search.value.toLowerCase().trim();
      let n=0;
      for(const row of rows){
        const match=(row.textContent+' '+row.dataset.keywords).toLowerCase().includes(q);
        row.hidden=!match;if(match)n++;
      }
      for(const group of groups)group.hidden=![...group.querySelectorAll('.directory-row')].some(r=>!r.hidden);
      if(empty)empty.hidden=n!==0;
    };
    search.addEventListener('input',run);
    run();
  }
})();
