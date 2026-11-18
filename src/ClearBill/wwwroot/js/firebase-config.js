// Firebase web config. These values are not secrets (App Check protects the AI endpoints).
// Firebase console → Project settings → Your apps → Web app → SDK setup and configuration → "Config".

// Firebase JS SDK version loaded from the gstatic CDN. Hybrid inference needs >= 12.5.0;
// initializeDeviceModel() (used by "Prepare on-device model") needs >= 12.14.0.
// Check the latest with:  npm view firebase version
export const FIREBASE_SDK_VERSION = "13.2.0";

export const firebaseConfig = {
    apiKey: "AIzaSyCAphKJ5BQNYQr04WeML-0lLGXyNyGD0B0",
    authDomain: "clearbill-12f5d.firebaseapp.com",
    projectId: "clearbill-12f5d",
    storageBucket: "clearbill-12f5d.firebasestorage.app",
    messagingSenderId: "1082007756594",
    appId: "1:1082007756594:web:cc52a8296f4a359608412b"
};

// App Check → Apps → your web app → reCAPTCHA Enterprise site key.
// On localhost a debug token is used instead (see README).
export const appCheckSiteKey = "6LcYMyUuAAAAAFVSa6P6ioopG3K7yp3moQIqc4IZ";

// Cloud model used for the analysis and letter steps (only redacted text is ever sent).
// Flash-Lite answers fastest and is usually less congested; plenty for reading one bill.
export const cloudModelName = "gemini-3.5-flash-lite";

// Used automatically if the main model is overloaded (HTTP 429/500/503) or doesn't answer in time.
export const fallbackCloudModelName = "gemini-3.8-flash";

// Give up on a single cloud attempt after this long and move on (retry / fallback model).
export const cloudAttemptTimeoutMs = 45000;
