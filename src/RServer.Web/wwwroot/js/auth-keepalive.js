import { initializeApp, getApps } from 'https://www.gstatic.com/firebasejs/11.4.0/firebase-app.js';
import { getAuth, onAuthStateChanged, signOut } from 'https://www.gstatic.com/firebasejs/11.4.0/firebase-auth.js';

// Automatically keeps the 14-day HttpOnly Firebase Session Cookie silently renewed
// using Firebase's persistent browserLocalPersistence session so users never have to re-enter passwords.
const body = document.body;
const apiKey = body?.dataset?.fbApiKey || '';
const projectId = body?.dataset?.fbProjectId || '';

if (apiKey && projectId) {
  const firebaseConfig = {
    apiKey,
    authDomain: body.dataset.fbAuthDomain || '',
    projectId,
    appId: body.dataset.fbAppId || ''
  };

  const app = getApps().length ? getApps()[0] : initializeApp(firebaseConfig);
  const auth = getAuth(app);
  const serverAuthed = body.dataset.serverAuthenticated === 'true';
  const RENEW_INTERVAL_MS = 45 * 60 * 1000; // Refresh official Firebase ID token every 45 min (before 60-min JWT expiry)

  // Hook Sign Out so Firebase client persistence is also cleared cleanly
  window.__rserverFirebaseSignOut = async () => {
    try { localStorage.removeItem('rserver_wiki_session_refreshed_at'); } catch { /* ignore */ }
    await signOut(auth);
  };

  async function syncServerCookie(user, forceReloadIfUnauthed) {
    try {
      const idToken = await user.getIdToken(true);
      const res = await fetch('/wiki/auth/session', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ idToken })
      });
      if (res.ok) {
        try { localStorage.setItem('rserver_wiki_session_refreshed_at', String(Date.now())); } catch { /* ignore */ }
        if (forceReloadIfUnauthed) {
          window.location.reload();
        }
      }
    } catch {
      // ignore transient network failures
    }
  }

  let renewalTimer = null;

  onAuthStateChanged(auth, async (user) => {
    if (renewalTimer) {
      clearInterval(renewalTimer);
      renewalTimer = null;
    }
    if (!user) return;
    if (window.location.pathname.endsWith('/login')) return;

    renewalTimer = setInterval(() => {
      if (auth.currentUser) {
        syncServerCookie(auth.currentUser, false);
      }
    }, RENEW_INTERVAL_MS);

    let lastRefreshed = 0;
    try {
      lastRefreshed = Number(localStorage.getItem('rserver_wiki_session_refreshed_at') || '0');
    } catch { /* ignore */ }

    const needsCookieRestore = !serverAuthed;
    const needsSlidingRenewal = Date.now() - lastRefreshed > RENEW_INTERVAL_MS;

    if (!needsCookieRestore && !needsSlidingRenewal) return;

    await syncServerCookie(user, needsCookieRestore);
  });
}
