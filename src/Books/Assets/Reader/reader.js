// Runs inside the WebView2 that shows a reflowable book.
// Talks to FlowReaderPage through chrome.webview messages.
(() => {
  'use strict';

  const host = window.chrome && window.chrome.webview;
  const post = message => host && host.postMessage(message);
  const main = document.querySelector('main');

  let blocks = [];
  let reportTimer = 0;
  let popup = null;
  let lastWheelZoom = 0;

  // ---------- Reading position ----------

  // Text blocks in document order; the index of the top one is the saved position.
  // sections[i] is the heading text of the chapter block i belongs to (for bookmarks).
  let sections = [];

  function indexBlocks() {
    blocks = Array.from(main.querySelectorAll('p, h1, h2, h3, h4, h5, h6, figure, .table, .empty-line'));
    let current = null;
    sections = blocks.map(block => {
      if (/^H[1-6]$/.test(block.tagName)) current = headingText(block);
      return current;
    });
  }

  function headingText(heading) {
    // Without footnote marks ("[i]") and with line breaks as ". ": "Глава 3. Начало".
    const copy = heading.cloneNode(true);
    copy.querySelectorAll('a.note, sup').forEach(n => n.remove());
    copy.querySelectorAll('br').forEach(br => br.replaceWith('. '));
    const text = copy.textContent
      .replace(/­/g, '')
      .replace(/\s+/g, ' ')
      .replace(/(\.\s*){2,}/g, '. ')
      .trim();
    return text.length > 80 ? text.slice(0, 79) + '…' : text || null;
  }

  function position() {
    const block = topBlock();
    return { block, progress: progress(), section: sections[block] || null };
  }

  function topBlock() {
    let lo = 0;
    let hi = blocks.length - 1;
    let found = 0;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      if (blocks[mid].getBoundingClientRect().bottom > 1) {
        found = mid;
        hi = mid - 1;
      } else {
        lo = mid + 1;
      }
    }
    return found;
  }

  function progress() {
    const max = document.documentElement.scrollHeight - innerHeight;
    return max > 0 ? Math.min(1, Math.max(0, scrollY / max)) : 1;
  }

  function report() {
    post({ type: 'position', ...position() });
  }

  function scheduleReport() {
    clearTimeout(reportTimer);
    reportTimer = setTimeout(report, 200);
  }

  function scrollToBlock(index) {
    const block = blocks[Math.max(0, Math.min(index, blocks.length - 1))];
    if (block) block.scrollIntoView({ block: 'start' });
  }

  // Changes the layout without losing the line the reader is on.
  function keepPosition(change) {
    const block = blocks[topBlock()];
    const before = block ? block.getBoundingClientRect().top : 0;
    change();
    if (block) scrollBy(0, block.getBoundingClientRect().top - before);
  }

  // ---------- Settings ----------

  function applySettings(s) {
    keepPosition(() => {
      const root = document.documentElement;
      root.dataset.theme = s.theme;
      root.style.setProperty('--font', s.font);
      root.style.setProperty('--size', s.size + 'px');
      root.style.setProperty('--line', String(s.lineHeight));
      root.style.setProperty('--width', s.width + 'em');
      root.style.setProperty('--align', s.justify ? 'justify' : 'left');
    });
    closePopup();
    scheduleReport();
  }

  // ---------- Footnotes and links ----------

  function closePopup() {
    if (!popup) return false;
    popup.remove();
    popup = null;
    return true;
  }

  function showNote(link, target) {
    closePopup();
    const content = target.cloneNode(true);
    content.removeAttribute('id');
    content.querySelectorAll('[id]').forEach(n => n.removeAttribute('id'));
    content.querySelectorAll('.title').forEach(n => n.remove());

    popup = document.createElement('div');
    popup.className = 'note-popup';
    popup.appendChild(content);
    document.body.appendChild(popup);

    const r = link.getBoundingClientRect();
    const w = popup.offsetWidth;
    const h = popup.offsetHeight;
    const left = Math.min(Math.max(16, r.left + r.width / 2 - w / 2), innerWidth - w - 16);
    let top = r.bottom + 8;
    if (top + h > innerHeight - 16 && r.top - 8 - h > 16) top = r.top - 8 - h;
    popup.style.left = (left + scrollX) + 'px';
    popup.style.top = (top + scrollY) + 'px';
  }

  document.addEventListener('click', e => {
    if (popup && popup.contains(e.target)) return;
    const link = e.target.closest('a');
    if (!link) {
      closePopup();
      return;
    }
    e.preventDefault();
    const href = link.getAttribute('href') || '';
    if (href.startsWith('#')) {
      const target = document.getElementById(decodeURIComponent(href.slice(1)));
      if (!target) return;
      if (link.classList.contains('note') || target.closest('.notes')) {
        showNote(link, target);
      } else {
        closePopup();
        target.scrollIntoView({ block: 'start' });
      }
    } else {
      post({ type: 'external', href });
    }
  });

  // ---------- Keyboard and wheel ----------

  addEventListener('keydown', e => {
    if (e.key === 'Escape') {
      e.preventDefault();
      if (!closePopup()) post({ type: 'command', name: 'back' });
      return;
    }
    if (e.ctrlKey && !e.altKey) {
      if (e.key === '+' || e.key === '=') {
        e.preventDefault();
        post({ type: 'command', name: 'font-bigger' });
      } else if (e.key === '-') {
        e.preventDefault();
        post({ type: 'command', name: 'font-smaller' });
      } else if (e.key === '0') {
        e.preventDefault();
        post({ type: 'command', name: 'font-reset' });
      }
      return;
    }
    if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
      e.preventDefault();
      scrollBy({ top: (e.key === 'ArrowRight' ? 1 : -1) * innerHeight * 0.9, behavior: 'smooth' });
    }
  });

  addEventListener('wheel', e => {
    if (!e.ctrlKey) return;
    e.preventDefault();
    const now = Date.now();
    if (now - lastWheelZoom < 120) return;
    lastWheelZoom = now;
    post({ type: 'command', name: e.deltaY < 0 ? 'font-bigger' : 'font-smaller' });
  }, { passive: false });

  // Copy without the soft hyphens inserted for line breaking.
  document.addEventListener('copy', e => {
    const text = getSelection().toString().replace(/­/g, '');
    if (!text) return;
    e.clipboardData.setData('text/plain', text);
    e.preventDefault();
  });

  addEventListener('scroll', scheduleReport, { passive: true });
  addEventListener('resize', () => {
    closePopup();
    scheduleReport();
  });

  // ---------- API for the host ----------

  window.reader = {
    applySettings,
    position,
    goToBlock(index) {
      closePopup();
      scrollToBlock(index);
      scheduleReport();
    },
    goTo(id) {
      const target = document.getElementById(id);
      if (!target) return;
      closePopup();
      target.scrollIntoView({ block: 'start' });
      scheduleReport();
    },
  };

  indexBlocks();
  const start = window.readerStart || {};
  if (start.block > 0) scrollToBlock(start.block);
  requestAnimationFrame(() => {
    report();
    post({ type: 'ready' });
  });
})();
