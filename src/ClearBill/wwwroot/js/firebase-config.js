// Firebase web config. These values are not secrets (App Check protects the AI endpoints).
// Firebase console → Project settings → Your apps → Web app → SDK setup and configuration → "Config".

// Firebase JS SDK version loaded from the gstatic CDN. Hybrid inference needs >= 12.5.0.
// Check the latest with:  npm view firebase version
export const FIREBASE_SDK_VERSION = "12.6.0";

export const firebaseConfig = {
  apiKey: "REPLACE_ME",
  authDomain: "REPLACE_ME.firebaseapp.com",
  projectId: "REPLACE_ME",
  storageBucket: "REPLACE_ME.firebasestorage.app",
  messagingSenderId: "REPLACE_ME",
  appId: "REPLACE_ME",
};

// App Check → Apps → your web app → reCAPTCHA Enterprise site key.
// On localhost a debug token is used instead (see README).
export const appCheckSiteKey = "REPLACE_ME";

// Cloud model used for the analysis and letter steps (only redacted text is ever sent).
export const cloudModelName = "gemini-3.8-flash";
