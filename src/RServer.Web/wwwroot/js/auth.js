import { initializeApp } from 'https://www.gstatic.com/firebasejs/11.4.0/firebase-app.js';
import { getAuth, GoogleAuthProvider, signInWithPopup } from 'https://www.gstatic.com/firebasejs/11.4.0/firebase-auth.js';

const root = document.getElementById('login-root');
const btn = document.getElementById('google-signin-btn');
const errBox = document.getElementById('login-error');
const fallbackLink = document.getElementById('open-browser-fallback');

function showError(msg, showFallback = false) {
  if (errBox) {
    errBox.textContent = msg;
    errBox.hidden = false;
  }
  if (fallbackLink && showFallback) {
    fallbackLink.href = window.location.href;
    fallbackLink.hidden = false;
  }
}

// Normalize 127.0.0.1 to localhost before Firebase Auth popup
const standaloneUrl = new URL(window.location.href);
if (standaloneUrl.hostname === '127.0.0.1') {
  standaloneUrl.hostname = 'localhost';
  window.location.replace(standaloneUrl.toString());
}

if (window.self !== window.top && fallbackLink) {
  fallbackLink.href = standaloneUrl.toString();
  fallbackLink.hidden = false;
}

if (root && btn) {
  const firebaseConfig = {
    apiKey: root.dataset.apiKey,
    authDomain: root.dataset.authDomain,
    projectId: root.dataset.projectId,
    appId: root.dataset.appId
  };

  const app = initializeApp(firebaseConfig);
  const auth = getAuth(app);
  const returnUrl = root.dataset.returnUrl || '/wiki';

  btn.addEventListener('click', async () => {
    if (errBox) errBox.hidden = true;
    btn.disabled = true;
    try {
      const provider = new GoogleAuthProvider();
      provider.addScope('https://www.googleapis.com/auth/drive.file');
      const result = await signInWithPopup(auth, provider);
      const cred = GoogleAuthProvider.credentialFromResult(result);
      if (cred?.accessToken) {
        window.__rserverDriveToken = cred.accessToken;
        window.__rserverDriveTokenExp = Date.now() + 50 * 60 * 1000;
      }

      const idToken = await result.user.getIdToken();
      const res = await fetch('/wiki/auth/session', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ idToken })
      });

      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        showError(body.error || 'Sign-in rejected.');
        btn.disabled = false;
        return;
      }

      window.location.href = returnUrl;
    } catch (err) {
      const code = err?.code || '';
      const popupIssue = ['auth/popup-blocked', 'auth/popup-closed-by-user', 'auth/cancelled-popup-request', 'auth/unauthorized-domain'].includes(code);
      showError(err?.message || 'Sign-in failed.', popupIssue);
      btn.disabled = false;
    }
  });
}
