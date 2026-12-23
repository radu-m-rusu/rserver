import { initializeApp, getApps } from 'https://www.gstatic.com/firebasejs/11.4.0/firebase-app.js';
import {
  getAuth,
  GoogleAuthProvider,
  signInWithPopup,
  signInWithEmailAndPassword,
  sendPasswordResetEmail,
  onAuthStateChanged,
  setPersistence,
  browserLocalPersistence
} from 'https://www.gstatic.com/firebasejs/11.4.0/firebase-auth.js';

const root = document.getElementById('login-root');
const googleBtn = document.getElementById('google-signin-btn');
const passwordForm = document.getElementById('password-login-form');
const passwordBtn = document.getElementById('password-signin-btn');
const forgotBtn = document.getElementById('forgot-password-btn');
const usernameInput = document.getElementById('login-username');
const passwordInput = document.getElementById('login-password');
const errBox = document.getElementById('login-error');
const successBox = document.getElementById('login-success');
const fallbackLink = document.getElementById('open-browser-fallback');

function clearAlerts() {
  if (errBox) errBox.hidden = true;
  if (successBox) successBox.hidden = true;
}

function showError(msg, showFallback = false) {
  if (successBox) successBox.hidden = true;
  if (errBox) {
    errBox.textContent = msg;
    errBox.hidden = false;
  }
  if (fallbackLink && showFallback) {
    fallbackLink.href = window.location.href;
    fallbackLink.hidden = false;
  }
}

function showSuccess(msg) {
  if (errBox) errBox.hidden = true;
  if (successBox) {
    successBox.textContent = msg;
    successBox.hidden = false;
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

if (root) {
  const firebaseConfig = {
    apiKey: root.dataset.apiKey,
    authDomain: root.dataset.authDomain,
    projectId: root.dataset.projectId,
    appId: root.dataset.appId
  };

  const app = getApps().length ? getApps()[0] : initializeApp(firebaseConfig);
  const auth = getAuth(app);
  const returnUrl = root.dataset.returnUrl || '/wiki';
  const usernameDomain = root.dataset.usernameDomain || 'rserver.wiki';

  async function exchangeSession(user) {
    const idToken = await user.getIdToken(true);
    const res = await fetch('/wiki/auth/session', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ idToken })
    });

    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      showError(body.error || 'Sign-in rejected.');
      return false;
    }

    try {
      localStorage.setItem('rserver_wiki_session_refreshed_at', String(Date.now()));
    } catch { /* ignore */ }
    window.location.href = returnUrl;
    return true;
  }

  // Silently resume an already-persisted Firebase session when redirected to /wiki/login
  let autoResumeTried = false;
  let manualSignInActive = false;
  onAuthStateChanged(auth, async (user) => {
    if (!user || autoResumeTried || manualSignInActive) return;
    autoResumeTried = true;
    try {
      await exchangeSession(user);
    } catch {
      // Allow manual sign-in below
    }
  });

  // 1. Simple Username / Email & Password Sign-In
  passwordForm?.addEventListener('submit', async (e) => {
    e.preventDefault();
    clearAlerts();

    const rawUser = (usernameInput?.value || '').trim().toLowerCase();
    const pwd = passwordInput?.value || '';
    if (!rawUser || !pwd) {
      showError('Please enter both email/username and password.');
      return;
    }

    const loginEmail = rawUser.includes('@') ? rawUser : `${rawUser}@${usernameDomain}`;
    if (passwordBtn) passwordBtn.disabled = true;
    manualSignInActive = true;

    try {
      await setPersistence(auth, browserLocalPersistence);
      const cred = await signInWithEmailAndPassword(auth, loginEmail, pwd);
      const ok = await exchangeSession(cred.user);
      if (!ok && passwordBtn) passwordBtn.disabled = false;
    } catch (err) {
      const code = err?.code || '';
      if (code === 'auth/operation-not-allowed') {
        showError('Email/Password sign-in is not yet enabled for this wiki.');
      } else if (code === 'auth/invalid-credential' || code === 'auth/wrong-password' || code === 'auth/user-not-found') {
        showError('Invalid email/username or password.');
      } else {
        showError(err?.message || 'Sign-in failed.');
      }
      if (passwordBtn) passwordBtn.disabled = false;
    } finally {
      manualSignInActive = false;
    }
  });

  // 1b. Forgot Password — sends a password reset link email via Firebase Authentication
  forgotBtn?.addEventListener('click', async () => {
    clearAlerts();

    const rawEmail = (usernameInput?.value || '').trim().toLowerCase();
    if (!rawEmail) {
      showError('Enter your email address (for example, radurusu@yahoo.com) above, then click "Forgot password?" to receive a reset link.');
      usernameInput?.focus();
      return;
    }

    if (!rawEmail.includes('@') || rawEmail.endsWith(`@${usernameDomain}`)) {
      showError(`Password reset emails require a real email address (not a short @${usernameDomain} username). Short usernames can be reset by an admin in Users.`);
      usernameInput?.focus();
      return;
    }

    const originalText = forgotBtn.textContent;
    forgotBtn.disabled = true;
    forgotBtn.textContent = 'Sending reset link...';

    try {
      const continueUrl = `${window.location.origin}/wiki/login`;
      try {
        await sendPasswordResetEmail(auth, rawEmail, { url: continueUrl, handleCodeInApp: false });
      } catch (innerErr) {
        const innerCode = innerErr?.code || '';
        if (innerCode === 'auth/unauthorized-continue-uri' || innerCode === 'auth/invalid-continue-uri') {
          await sendPasswordResetEmail(auth, rawEmail);
        } else {
          throw innerErr;
        }
      }

      showSuccess(`Password reset link sent to ${rawEmail}. Check your inbox (and spam folder) and follow the link to set a new password.`);
    } catch (err) {
      const code = err?.code || '';
      if (code === 'auth/invalid-email') {
        showError('Please enter a valid email address.');
      } else if (code === 'auth/too-many-requests') {
        showError('Too many reset requests. Please wait a few minutes and try again.');
      } else {
        showError(err?.message || 'Could not send password reset email.');
      }
    } finally {
      forgotBtn.disabled = false;
      forgotBtn.textContent = originalText;
    }
  });

  // 2. Google Sign-In
  googleBtn?.addEventListener('click', async () => {
    clearAlerts();
    googleBtn.disabled = true;
    try {
      await setPersistence(auth, browserLocalPersistence);
      const provider = new GoogleAuthProvider();
      provider.addScope('https://www.googleapis.com/auth/drive.file');
      const result = await signInWithPopup(auth, provider);
      const cred = GoogleAuthProvider.credentialFromResult(result);
      if (cred?.accessToken) {
        window.__rserverDriveToken = cred.accessToken;
        window.__rserverDriveTokenExp = Date.now() + 50 * 60 * 1000;
      }

      const ok = await exchangeSession(result.user);
      if (!ok) googleBtn.disabled = false;
    } catch (err) {
      const code = err?.code || '';
      const popupIssue = ['auth/popup-blocked', 'auth/popup-closed-by-user', 'auth/cancelled-popup-request', 'auth/unauthorized-domain'].includes(code);
      showError(err?.message || 'Sign-in failed.', popupIssue);
      googleBtn.disabled = false;
    }
  });
}
