(() => {
  const story = document.querySelector('.story');
  const screen = document.querySelector('.screen');
  const wrap = document.querySelector('.island-wrap');
  const count = document.getElementById('count');
  const stops = document.querySelectorAll('.stop');
  const STATES = 6;
  const NOTICE = 3; // the notification state
  const DESIGN_WIDTH = 492; // screen width at which the island has the app's own size
  const MAX_ZOOM = 1.26;

  // Notification state: the message scrolls by, a click opens the list, and resting
  // the mouse on it extends the panel. Everything has been shown after about 4 seconds.
  const PHASES = [['row', 2600], ['list', 1000], ['tall', 4600]];
  let noticeTimer = 0;
  const still = window.matchMedia('(prefers-reduced-motion: reduce)');
  function playNotice(on) {
    clearTimeout(noticeTimer);
    if (!on) { delete story.dataset.phase; return; }
    if (still.matches) { story.dataset.phase = 'tall'; return; }
    const show = (n) => {
      story.dataset.phase = PHASES[n][0];
      noticeTimer = setTimeout(show, PHASES[n][1], (n + 1) % PHASES.length);
    };
    show(0);
  }

  // Pick the story state from how far the sticky section has been scrolled.
  // The notification step has more to show, so it gets a longer stretch of the scroll.
  const LENGTH = [1, 1, 1, 1.7, 1, 1];
  const TOTAL = LENGTH.reduce((a, b) => a + b);
  // scrolled share of the story -> position on the route, where every step is equally long
  function toRoute(scrolled) {
    let left = scrolled * TOTAL;
    let i = 0;
    while (i < STATES - 1 && left >= LENGTH[i]) left -= LENGTH[i++];
    return Math.min(1, (i + left / LENGTH[i]) / STATES);
  }
  const middleOf = (i) => (LENGTH.slice(0, i).reduce((a, b) => a + b, 0) + LENGTH[i] / 2) / TOTAL;

  let current = -1;
  let pick = 0; // step shown while the story is folded
  let replay = false; // a link to the story was clicked: show it from the first step
  function onScroll() {
    const r = story.getBoundingClientRect();
    const travel = r.height - window.innerHeight;
    const p = story.classList.contains('seen') ? (replay ? 0 : (pick + 0.5) / STATES) : toRoute(Math.min(1, Math.max(0, -r.top / travel)));
    story.style.setProperty('--p', p.toFixed(4));
    const i = Math.min(STATES - 1, Math.floor(p * STATES + 1e-6));
    if (i !== current) {
      current = i;
      story.dataset.state = String(i);
      count.textContent = String(i + 1).padStart(2, '0');
      stops.forEach((s, n) => (n === i ? s.setAttribute('aria-current', 'step') : s.removeAttribute('aria-current')));
      playNotice(i === NOTICE);
    }
  }

  // Zoom the island with the screen it sits on, so it keeps the same proportion.
  function onResize() {
    const s = Math.min(MAX_ZOOM, screen.clientWidth / DESIGN_WIDTH);
    wrap.style.setProperty('--s', s.toFixed(3));
    onScroll();
  }

  // Once the story has been scrolled past, fold it to one screen so the way back up doesn't
  // replay every step. Back above it, it unfolds again. Whatever is on screen stays in place.
  const after = story.nextElementSibling;
  function fold(seen) {
    if (story.classList.contains('seen') === seen) return;
    const root = document.documentElement;
    root.style.overflowAnchor = 'none'; // the position is kept here, not by the browser as well
    const past = story.getBoundingClientRect().bottom < window.innerHeight;
    pick = STATES - 1;
    const before = after.getBoundingClientRect().top;
    story.classList.toggle('seen', seen);
    if (past) window.scrollBy({ top: after.getBoundingClientRect().top - before, behavior: 'instant' });
    requestAnimationFrame(() => requestAnimationFrame(() => { root.style.overflowAnchor = ''; }));
    try { sessionStorage.setItem('story-seen', seen ? '1' : ''); } catch { /* storage blocked */ }
    onScroll();
  }
  // Only when scrolling has stopped: moving the page mid-scroll would cut the scroll short.
  function onSettled() {
    const r = story.getBoundingClientRect();
    if (r.bottom < window.innerHeight * 0.95) fold(true); // the last step has started to leave
    else if (r.top > window.innerHeight / 2 || (replay && Math.abs(r.top) < 2)) fold(false);
    replay = false;
    onScroll();
  }
  if ('onscrollend' in window) {
    document.addEventListener('scrollend', onSettled);
  } else {
    let settle = 0;
    let touching = false;
    const wait = () => { clearTimeout(settle); if (!touching) settle = setTimeout(onSettled, 200); };
    window.addEventListener('scroll', wait, { passive: true });
    window.addEventListener('touchstart', () => { touching = true; clearTimeout(settle); }, { passive: true });
    for (const t of ['touchend', 'touchcancel']) window.addEventListener(t, () => { touching = false; wait(); }, { passive: true });
  }
  // The stops under the captions jump straight to one step.
  stops.forEach((s, i) => s.addEventListener('click', () => {
    const top = story.getBoundingClientRect().top + window.scrollY;
    if (story.classList.contains('seen')) {
      pick = i; // folded: change the step in place, so the way up and down stays short
      onScroll();
      window.scrollTo({ top });
    } else {
      window.scrollTo({ top: top + (story.offsetHeight - window.innerHeight) * middleOf(i), behavior: 'instant' });
    }
  }));
  // Links to the story show it from the first step; it unfolds on arrival, not during the scroll.
  document.querySelectorAll('a[href="#story"]').forEach((a) => a.addEventListener('click', () => { replay = true; onScroll(); }));
  // On reload the browser restores the scroll position, so restore the height it was measured with.
  try {
    const nav = performance.getEntriesByType('navigation')[0];
    if (nav && nav.type !== 'navigate' && sessionStorage.getItem('story-seen')) { story.classList.add('seen'); pick = STATES - 1; }
  } catch { /* storage blocked */ }

  let ticking = false;
  window.addEventListener('scroll', () => {
    if (!ticking) {
      ticking = true;
      requestAnimationFrame(() => { onScroll(); ticking = false; });
    }
  }, { passive: true });
  window.addEventListener('resize', onResize);
  onResize();

  // Navigation island: hover opens it on desktop; tap toggles it on touch screens.
  const isle = document.getElementById('isle');
  const head = isle.querySelector('.isle-head');
  head.addEventListener('click', () => {
    const open = !isle.classList.contains('open');
    isle.classList.toggle('open', open);
    head.setAttribute('aria-expanded', String(open));
  });
  isle.querySelectorAll('.isle-links a').forEach((a) => a.addEventListener('click', () => {
    isle.classList.remove('open');
    head.setAttribute('aria-expanded', 'false');
  }));
  document.addEventListener('click', (e) => {
    if (!isle.contains(e.target)) { isle.classList.remove('open'); head.setAttribute('aria-expanded', 'false'); }
  });

  // Real time in the clock view.
  const clock = document.getElementById('clock');
  const date = document.getElementById('date');
  const idleTime = document.getElementById('idle-time');
  const idleDate = document.getElementById('idle-date');
  const WEEK = ['日', '一', '二', '三', '四', '五', '六'];
  function tick() {
    const d = new Date();
    clock.textContent = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
    date.textContent = `${d.getMonth() + 1}月${d.getDate()}日 星期${WEEK[d.getDay()]}`;
    idleTime.textContent = clock.textContent;
    idleDate.textContent = `${d.getMonth() + 1}/${d.getDate()} 週${WEEK[d.getDay()]}`;
    setTimeout(tick, (60 - d.getSeconds()) * 1000);
  }
  tick();

  // Point the download button straight at the latest installer and show its version.
  // If GitHub can't be reached, the button keeps linking to the Releases page.
  const dlBtn = document.getElementById('dl-btn');
  const dlVer = document.getElementById('dl-ver');
  const dlSha = document.getElementById('dl-sha');
  fetch('https://api.github.com/repos/erich-5245/island/releases/latest', { headers: { Accept: 'application/vnd.github+json' } })
    .then((r) => (r.ok ? r.json() : Promise.reject(r.status)))
    .then((rel) => {
      const exe = rel.assets.find((a) => /\.exe$/i.test(a.name));
      if (!exe) return;
      dlBtn.href = exe.browser_download_url;
      const mb = Math.max(1, Math.round(exe.size / 1048576));
      const d = new Date(rel.published_at);
      dlVer.textContent = `${rel.tag_name} · ${mb} MB · ${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()} 發布 · `;
      const sha = rel.assets.find((a) => /\.sha256$/i.test(a.name));
      if (sha) dlSha.href = sha.browser_download_url;
    })
    .catch(() => {});

  // Fade sections in as they enter the viewport.
  const io = new IntersectionObserver((entries) => {
    for (const e of entries) {
      if (e.isIntersecting) { e.target.classList.add('in'); io.unobserve(e.target); }
    }
  }, { threshold: 0.15 });
  document.querySelectorAll('.reveal').forEach((el) => io.observe(el));
})();
