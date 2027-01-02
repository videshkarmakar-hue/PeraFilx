/* ===== PeraFlix motion layer script ===== */
(function () {
  'use strict';
  if (window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;

  function all(sel, root) {
    return Array.prototype.slice.call((root || document).querySelectorAll(sel));
  }
  function one(sel, root) {
    return (root || document).querySelector(sel);
  }
  function isHidden(el) {
    if (!el || el.hidden) return true;
    var cs = window.getComputedStyle(el);
    return cs.display === 'none' || cs.visibility === 'hidden';
  }

  var observer = null;
  if ('IntersectionObserver' in window) {
    observer = new IntersectionObserver(function (entries) {
      entries.forEach(function (entry) {
        if (!entry.isIntersecting) return;
        var el = entry.target;
        observer.unobserve(el);
        var cls = el.getAttribute('data-pf-cls') || 'pf-enter';
        el.classList.remove('pf-armed');
        el.classList.add(cls);
        var clean = function (e) {
          if (e.target !== el) return;
          el.classList.remove(cls);
          el.removeEventListener('animationend', clean);
        };
        el.addEventListener('animationend', clean);
        window.setTimeout(function () {
          el.classList.remove(cls);
          el.removeEventListener('animationend', clean);
        }, 1600);
      });
    }, { root: null, rootMargin: '0px 0px -32px 0px', threshold: 0.04 });
  }

  function reveal(el, delay, cls) {
    if (!el || el.getAttribute('data-pf-reveal') || isHidden(el)) return;
    el.setAttribute('data-pf-reveal', '1');
    el.style.setProperty('--pf-delay', (delay || 0) + 'ms');
    var c = cls || 'pf-enter';
    el.setAttribute('data-pf-cls', c);
    if (observer) {
      el.classList.add('pf-armed');
      observer.observe(el);
    } else {
      el.classList.add(c);
    }
  }

  function replay(el, delay, cls) {
    if (!el) return;
    var c = cls || 'pf-swap';
    ['pf-armed', 'pf-enter', 'pf-enter-soft', 'pf-enter-nav', 'pf-swap', 'pf-pop', 'pf-pop-in'].forEach(function (name) {
      el.classList.remove(name);
    });
    el.style.setProperty('--pf-delay', (delay || 0) + 'ms');
    void el.offsetWidth;
    el.classList.add(c);
    var clean = function (e) {
      if (e.target !== el) return;
      el.classList.remove(c);
      el.removeEventListener('animationend', clean);
    };
    el.addEventListener('animationend', clean);
    window.setTimeout(function () {
      el.classList.remove(c);
      el.removeEventListener('animationend', clean);
    }, 1500);
  }

  /* Slide the navigation in on load */
  var navTargets = all('.floating-nav, aside, nav[aria-label="Primary"]').filter(function (el, i, list) {
    if (el.closest('.update-dialog') || el.closest('main')) return false;
    return !list.some(function (other) { return other !== el && other.contains(el); });
  });
  navTargets.forEach(function (nav) {
    nav.classList.add('pf-enter-nav');
    var clean = function (e) {
      if (e.target !== nav) return;
      nav.classList.remove('pf-enter-nav');
      nav.removeEventListener('animationend', clean);
    };
    nav.addEventListener('animationend', clean);
    window.setTimeout(function () { nav.classList.remove('pf-enter-nav'); }, 1200);
  });

  /* Headers that sit outside <main> (Tailwind appearance screen) */
  all('header').forEach(function (head) {
    if (head.closest('main') || head.closest('.update-dialog') || head.closest('.splash-shell')) return;
    reveal(head, 60, 'pf-enter');
  });

  /* Staggered reveal groups: [container, item, step ms, base delay ms] */
  var groups = [
    ['.poster-grid', '.poster-card', 55, 120],
    ['.genre-grid', '.genre-card', 34, 110],
    ['.top10-grid', '.rank-card', 60, 140],
    ['.settings-cards', '.setting-card', 60, 120],
    ['.category-grid', '.cat-card', 55, 120],
    ['.recent-grid', '.recent-card', 60, 120],
    ['.notes-card', '.note-row', 70, 100],
    ['.prefs-grid', '.pref-card', 70, 100],
    ['.quality-list', '.quality-item', 70, 130],
    ['.settings-grid', '.setting-tile', 65, 120],
    ['.rating-pills', '.rate-btn', 24, 130],
    ['.detail-tabs', '.tab-btn', 50, 100],
    ['.category-pills', '.pill-btn', 55, 100],
    ['.subnav-list', ':scope > li', 45, 80],
    ['.grid', 'a[data-component-id="card-interactive"]', 60, 140]
  ];

  groups.forEach(function (def) {
    all(def[0]).forEach(function (box) {
      if (box.closest('.update-dialog')) return;
      var items = all(def[1], box);
      if (!items.length) return;
      box.setAttribute('data-pf-group', '1');
      items.forEach(function (item, i) {
        reveal(item, def[3] + Math.min(i, 9) * def[2], 'pf-enter');
      });
    });
  });

  /* Reveal main blocks in sequence: headers, cards, sections, player controls */
  all('main').forEach(function (main) {
    if (main.classList.contains('stage') || main.classList.contains('splash-shell')) return;
    var kids = Array.prototype.filter.call(main.children, function (el) {
      if (/^(SCRIPT|STYLE)$/.test(el.tagName)) return false;
      if (el.classList.contains('video-stage')) return false;
      if (el.classList.contains('glow-tl') || el.classList.contains('glow-br')) return false;
      if (el.classList.contains('update-dialog')) return false;
      if (el.getAttribute('data-pf-group') === '1') return false;
      return true;
    });
    kids.forEach(function (el, i) {
      reveal(el, Math.min(i, 4) * 70, 'pf-enter');
    });
  });

  /* Stagger rates for menus, release notes and score pills */
  all('.quality-option').forEach(function (el, i) { el.style.setProperty('--pf-i', i); });
  all('.quality-panel').forEach(function (panel) {
    all('.mirror-chip', panel).forEach(function (el, i) { el.style.setProperty('--pf-i', i); });
  });
  all('#notesList').forEach(function (list) {
    var stamp = function () {
      all('li', list).forEach(function (li, i) { li.style.setProperty('--pf-i', i); });
    };
    stamp();
    if ('MutationObserver' in window) {
      new MutationObserver(stamp).observe(list, { childList: true });
    }
  });

  /* Micro-interactions on state change */
  function onClick(sel, fn) {
    all(sel).forEach(function (el) {
      el.addEventListener('click', function (e) { fn(el, e); });
    });
  }

  onClick('#nextDeckBtn, #surpriseBtn, #next-deck-btn, #surprise-btn, .deck-card', function () {
    var info = one('.hero-info');
    if (!info) {
      var title = one('#hero-title');
      if (title) info = title.parentElement;
    }
    if (!info) return;
    all(':scope > *', info).forEach(function (el, i) {
      replay(el, Math.min(i, 4) * 32, 'pf-swap');
    });
  });

  onClick('.pill-btn, .tab-btn', function () {
    if (one('.poster-grid')) {
      all('.poster-grid .poster-card').forEach(function (el, i) {
        replay(el, Math.min(i, 8) * 45, 'pf-swap');
      });
    } else if (one('.top10-grid')) {
      all('.top10-grid .rank-card').forEach(function (el, i) {
        replay(el, Math.min(i, 6) * 55, 'pf-swap');
      });
    } else if (one('.watch-section')) {
      all('.watch-section > .sources-block, .watch-section > .community-card').forEach(function (el, i) {
        replay(el, i * 70, 'pf-enter-soft');
      });
    }
  });

  onClick('.subnav-btn', function () {
    replay(one('.panel-heading'), 0, 'pf-swap');
    all('.settings-cards .setting-card').forEach(function (el, i) {
      replay(el, 40 + Math.min(i, 6) * 55, 'pf-swap');
    });
  });

  onClick('.cat-card, .sev-btn, .opt-pill, .rate-btn, .genre-card, .tile-radio, .mirror-chip', function (el) {
    replay(el, 0, 'pf-pop');
  });

  onClick('#saveBtn', function (el) {
    replay(el.querySelector('svg') || el, 0, 'pf-pop');
  });
  onClick('#fav-btn', function (el) {
    replay(el.querySelector('.material-symbols-outlined') || el, 0, 'pf-pop');
  });
  onClick('.btn-primary', function (el) {
    if (el.closest('.form-footer')) return;
    replay(el, 0, 'pf-pop');
  });
  onClick('#attachBtn, #resetFormBtn', function (el) {
    replay(el, 0, 'pf-pop');
  });
  onClick('#submitBtn', function (el) {
    replay(el, 0, 'pf-pop');
    var label = one('#submitLabel', el);
    if (label) replay(label, 60, 'pf-swap');
  });
  onClick('#resetFormBtn', function () {
    var card = one('.form-card');
    if (card) replay(card, 0, 'pf-enter-soft');
  });

  onClick('#qualityBtn', function () {
    var menu = one('#qualityMenu');
    if (!menu || !menu.classList.contains('is-open')) return;
    all('.quality-option', menu).forEach(function (opt, i) {
      replay(opt, 30 + i * 40, 'pf-enter-soft');
    });
  });

  /* Spin the refresh icon while update checks run */
  all('#checkBtn').forEach(function (btn) {
    var sync = function () {
      var svg = btn.querySelector('svg');
      if (!svg) return;
      var checking = /checking/i.test(btn.textContent || '');
      svg.classList.toggle('pf-spin', checking);
    };
    btn.addEventListener('click', function () {
      var svg = btn.querySelector('svg');
      if (svg) svg.classList.add('pf-spin');
      window.setTimeout(sync, 40);
    });
    if ('MutationObserver' in window) {
      new MutationObserver(sync).observe(btn, { childList: true, subtree: true, characterData: true });
    }
  });

  /* Replay visible setting tiles when the appearance search filters them */
  all('#settings-search').forEach(function (input) {
    input.addEventListener('input', function () {
      var visible = all('.setting-tile').filter(function (tile) { return !tile.hidden; });
      visible.forEach(function (tile, i) {
        replay(tile, Math.min(i, 5) * 40, 'pf-swap');
      });
    });
  });
})();
