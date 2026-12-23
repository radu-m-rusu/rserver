(function () {
  const csrfToken = document.querySelector('meta[name="csrf-token"]')?.getAttribute('content') || '';
  const titleInput = document.getElementById('title-input');
  const slugInput = document.getElementById('slug-input');
  const textarea = document.getElementById('markdown-textarea');
  const preview = document.getElementById('markdown-preview');
  const fileInput = document.getElementById('editor-file-input');
  const uploadStatus = document.getElementById('upload-status');
  const connectDriveBtn = document.getElementById('connect-drive-btn');
  const driveBtnLabel = document.getElementById('drive-btn-label');

  // Auto-generate slug when creating a new page
  if (titleInput && slugInput && !slugInput.readOnly) {
    let userEditedSlug = slugInput.value.trim().length > 0;
    slugInput.addEventListener('input', () => { userEditedSlug = slugInput.value.trim().length > 0; });
    titleInput.addEventListener('input', () => {
      if (userEditedSlug) return;
      slugInput.value = titleInput.value
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/^-+|-+$/g, '')
        .slice(0, 120);
    });
  }

  // Debounced live Markdown preview
  let previewTimer = null;
  async function updatePreview() {
    if (!textarea || !preview) return;
    try {
      const res = await fetch('/wiki/api/preview', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': csrfToken },
        body: JSON.stringify({ markdown: textarea.value })
      });
      if (res.ok) {
        const data = await res.json();
        preview.innerHTML = data.html;
      }
    } catch {
      // ignore transient network errors
    }
  }

  if (textarea) {
    textarea.addEventListener('input', () => {
      clearTimeout(previewTimer);
      previewTimer = setTimeout(updatePreview, 250);
    });
    if (textarea.value.trim().length > 0 && preview && preview.innerHTML.trim().length === 0) {
      updatePreview();
    }
  }

  // Client-side GSI Google Drive authorization (scope: drive.file, in-memory token only)
  let tokenClient = null;
  function getDriveAccessTokenInteractive() {
    return new Promise((resolve, reject) => {
      const clientId = document.body.getAttribute('data-google-client-id') || '';
      if (!clientId) {
        reject(new Error('Google Drive OAuth Client ID is not configured yet. Files still upload via wiki storage cache.'));
        return;
      }
      if (!window.google?.accounts?.oauth2) {
        reject(new Error('Google Identity Services script is still loading. Please retry in a moment.'));
        return;
      }
      if (!tokenClient) {
        tokenClient = window.google.accounts.oauth2.initTokenClient({
          client_id: clientId,
          scope: 'https://www.googleapis.com/auth/drive.file',
          callback: (resp) => {
            if (resp.error || !resp.access_token) {
              reject(new Error(resp.error_description || resp.error || 'Drive authorization failed.'));
              return;
            }
            window.__rserverDriveToken = resp.access_token;
            window.__rserverDriveTokenExp = Date.now() + ((resp.expires_in || 3599) - 300) * 1000;
            if (driveBtnLabel) driveBtnLabel.textContent = 'My Drive/bin Linked ✓';
            resolve(resp.access_token);
          },
          error_callback: (err) => reject(new Error(err.message || err.type || 'Popup closed'))
        });
      }
      tokenClient.requestAccessToken({});
    });
  }

  connectDriveBtn?.addEventListener('click', async () => {
    try {
      if (uploadStatus) uploadStatus.textContent = 'Authorizing My Drive/bin...';
      await getDriveAccessTokenInteractive();
      if (uploadStatus) uploadStatus.textContent = 'Connected to personal Google Drive (My Drive/bin) for this session.';
    } catch (err) {
      if (uploadStatus) uploadStatus.textContent = err.message;
    }
  });

  // Upload helper (images & binary files -> My Drive/bin when linked + wiki cache)
  async function uploadFiles(fileList) {
    if (!fileList || !fileList.length) return;
    const slug = (slugInput?.value || 'home').trim() || 'home';

    for (const file of fileList) {
      if (uploadStatus) uploadStatus.textContent = `Uploading ${file.name}...`;
      const formData = new FormData();
      formData.append('file', file);
      formData.append('pageSlug', slug);

      const headers = { 'X-CSRF-TOKEN': csrfToken };
      if (window.__rserverDriveToken && Date.now() < window.__rserverDriveTokenExp) {
        headers['X-Drive-Access-Token'] = window.__rserverDriveToken;
      }

      try {
        const res = await fetch('/wiki/api/files/upload', { method: 'POST', headers, body: formData });
        const data = await res.json();
        if (!res.ok) {
          if (uploadStatus) uploadStatus.textContent = data.error || `Failed to upload ${file.name}`;
          continue;
        }
        insertAtCursor(textarea, `\n${data.markdown}\n`);
        updatePreview();
        const dest = data.storageProvider === 'GoogleDrive' ? `Saved to ${data.storageFolder}` : 'Uploaded to wiki';
        if (uploadStatus) uploadStatus.textContent = data.warning || `${dest}: ${data.fileName}`;
      } catch (err) {
        if (uploadStatus) uploadStatus.textContent = `Upload error: ${err.message}`;
      }
    }
  }

  fileInput?.addEventListener('change', async () => {
    await uploadFiles(fileInput.files);
    fileInput.value = '';
  });

  textarea?.addEventListener('dragover', (e) => { e.preventDefault(); });
  textarea?.addEventListener('drop', async (e) => {
    if (e.dataTransfer?.files?.length) {
      e.preventDefault();
      await uploadFiles(e.dataTransfer.files);
    }
  });

  textarea?.addEventListener('paste', async (e) => {
    const items = e.clipboardData?.files;
    if (items && items.length > 0) {
      e.preventDefault();
      await uploadFiles(items);
    }
  });

  // Ctrl+S / Cmd+S quick save
  document.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
      const form = document.getElementById('wiki-editor-form');
      if (form) {
        e.preventDefault();
        form.requestSubmit();
      }
    }
  });

  function insertAtCursor(el, text) {
    if (!el) return;
    const start = el.selectionStart ?? el.value.length;
    const end = el.selectionEnd ?? el.value.length;
    el.value = el.value.slice(0, start) + text + el.value.slice(end);
    el.selectionStart = el.selectionEnd = start + text.length;
    el.focus();
  }
})();
