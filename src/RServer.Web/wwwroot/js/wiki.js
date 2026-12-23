(function () {
  const csrfToken = document.querySelector('meta[name="csrf-token"]')?.getAttribute('content') || '';

  // In-memory Drive OAuth token holder (never localStorage/sessionStorage)
  window.__rserverDriveToken = window.__rserverDriveToken || null;
  window.__rserverDriveTokenExp = window.__rserverDriveTokenExp || 0;

  // Theme toggle
  const savedTheme = localStorage.getItem('rserver-wiki-theme');
  if (savedTheme === 'dark' || (!savedTheme && window.matchMedia('(prefers-color-scheme: dark)').matches)) {
    document.documentElement.setAttribute('data-theme', 'dark');
  }

  document.getElementById('theme-toggle')?.addEventListener('click', () => {
    const isDark = document.documentElement.getAttribute('data-theme') === 'dark';
    const next = isDark ? 'light' : 'dark';
    document.documentElement.setAttribute('data-theme', next);
    localStorage.setItem('rserver-wiki-theme', next);
  });

  // Mobile sidebar toggle
  document.getElementById('sidebar-toggle')?.addEventListener('click', () => {
    document.getElementById('wiki-sidebar')?.classList.toggle('open');
  });

  // Sign out
  document.getElementById('logout-btn')?.addEventListener('click', async () => {
    window.__rserverDriveToken = null;
    window.__rserverDriveTokenExp = 0;
    try { await window.__rserverFirebaseSignOut?.(); } catch { /* ignore */ }
    await fetch('/wiki/auth/logout', { method: 'POST' });
    window.location.href = '/wiki';
  });

  // Instant Search Box ("/" or Ctrl+K / Cmd+K)
  const searchInput = document.getElementById('wiki-search-input');
  const dropdown = document.getElementById('wiki-search-dropdown');
  let searchTimer = null;

  document.addEventListener('keydown', (e) => {
    if (!searchInput) return;
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
      e.preventDefault();
      searchInput.focus();
      searchInput.select();
    } else if (e.key === '/' && document.activeElement !== searchInput && !/INPUT|TEXTAREA/.test(document.activeElement?.tagName || '')) {
      e.preventDefault();
      searchInput.focus();
    } else if (e.key === 'Escape' && dropdown) {
      dropdown.hidden = true;
    }
  });

  if (searchInput && dropdown) {
    searchInput.addEventListener('input', () => {
      clearTimeout(searchTimer);
      const q = searchInput.value.trim();
      if (!q) {
        dropdown.hidden = true;
        dropdown.innerHTML = '';
        return;
      }
      searchTimer = setTimeout(async () => {
        try {
          const res = await fetch(`/wiki/api/search?q=${encodeURIComponent(q)}&limit=8`);
          if (!res.ok) return;
          const items = await res.json();
          if (!items.length) {
            dropdown.innerHTML = '<div class="search-empty">No matching pages found</div>';
          } else {
            dropdown.innerHTML = items.map((item) => {
              const badge = item.isPublic ? '' : ' <span class="badge badge-private">Private</span>';
              const safeTitle = escapeHtml(item.title);
              return `<a class="search-item" href="${item.url}"><strong>${safeTitle}</strong>${badge}<div class="search-snippet">${item.snippetHtml || ''}</div></a>`;
            }).join('');
          }
          dropdown.hidden = false;
        } catch {
          // ignore transient errors
        }
      }, 150);
    });

    document.addEventListener('click', (e) => {
      if (!dropdown.contains(e.target) && e.target !== searchInput) {
        dropdown.hidden = true;
      }
    });
  }

  // Delete attachment buttons
  document.querySelectorAll('.delete-attachment-btn').forEach((btn) => {
    btn.addEventListener('click', async () => {
      const id = btn.getAttribute('data-id');
      if (!id || !confirm('Remove this attachment?')) return;
      const headers = { 'X-CSRF-TOKEN': csrfToken };
      if (window.__rserverDriveToken && Date.now() < window.__rserverDriveTokenExp) {
        headers['X-Drive-Access-Token'] = window.__rserverDriveToken;
      }
      const res = await fetch(`/wiki/files/${encodeURIComponent(id)}`, { method: 'DELETE', headers });
      if (res.ok) {
        btn.closest('li')?.remove();
      }
    });
  });

  // Homepage Download Website as ZIP button
  const exportForm = document.getElementById('export-zip-form');
  if (exportForm) {
    exportForm.addEventListener('submit', () => {
      const tokenField = document.getElementById('export-drive-token');
      if (tokenField && window.__rserverDriveToken && Date.now() < window.__rserverDriveTokenExp) {
        tokenField.value = window.__rserverDriveToken;
      }
      const btn = document.getElementById('download-zip-btn');
      if (btn) {
        const original = btn.textContent;
        btn.textContent = 'Preparing ZIP...';
        setTimeout(() => { btn.textContent = original; }, 4000);
      }
    });
  }

  // Sync Offline Copy apply form: forward in-memory Drive token when connected
  const syncApplyForm = document.getElementById('sync-apply-form');
  if (syncApplyForm) {
    syncApplyForm.addEventListener('submit', () => {
      const tokenField = document.getElementById('sync-drive-token');
      if (tokenField && window.__rserverDriveToken && Date.now() < window.__rserverDriveTokenExp) {
        tokenField.value = window.__rserverDriveToken;
      }
    });
  }

  function escapeHtml(s) {
    return String(s || '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  }
})();
