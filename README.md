# ClearBill

**Understand and dispute medical bills with AI, without handing your health information to the cloud.**

ClearBill is a Blazor WebAssembly app built for [#BuildHybridAI 2026](https://firebasehybridaihackathon.devpost.com/).
It uses **Firebase AI Logic hybrid inference** so the on-device model acts as a *privacy firewall*:

| Step | Where it runs | Firebase AI Logic mode | Why |
|---|---|---|---|
| Read a photo of the bill | Gemini Nano, in the browser | `ONLY_ON_DEVICE` | The raw image is full of personal health information |
| Find names, addresses, DOB, member/account IDs | Gemini Nano + deterministic patterns | `ONLY_ON_DEVICE` | Fails closed: no local model means nothing is sent |
| Show exactly what will leave the device | Browser (C#) | – | The user approves the outgoing text |
| Explain each charge, find overbilling, list questions | Gemini in the cloud | `ONLY_IN_CLOUD` | Needs a large model, but only sees `[PERSON_1]`-style tokens |
| Draft a dispute letter | Gemini in the cloud | `ONLY_IN_CLOUD` | Same: redacted input only |
| Put your real details back into the results | Browser (C#) | – | The token map never leaves the device |
| **Ask about a charge** (chat) | Gemini Nano if available, otherwise Gemini in the cloud | `PREFER_ON_DEVICE` | Fast, works offline on-device; the SDK falls back to the cloud automatically. Prompts are built from redacted data and the question itself is redacted, so the fallback is safe |

Every result shows a badge with the SDK's `inferenceSource` (`ON_DEVICE` / `IN_CLOUD`), so you can see where each step ran.
Click a cloud badge to see the **exact text that was sent**. ClearBill uses three of the four inference modes, each for a reason.

## Where Firebase AI Logic is called

- [`src/ClearBill/wwwroot/js/clearbill-ai.js`](src/ClearBill/wwwroot/js/clearbill-ai.js) imports `firebase/ai` and creates
  one `GenerativeModel` per job (`getGenerativeModel` with `InferenceMode.ONLY_ON_DEVICE` / `ONLY_IN_CLOUD`,
  `onDeviceParams.promptOptions.responseConstraint` for on-device JSON, `inCloudParams.generationConfig.responseSchema` for cloud JSON).
- [`src/ClearBill/Services/HybridAiClient.cs`](src/ClearBill/Services/HybridAiClient.cs) calls it from C# via `IJSRuntime`.
  (Hybrid inference is only in the Firebase JS SDK, so Blazor reaches it through JS interop.)
- [`src/ClearBill/Services/RedactionService.cs`](src/ClearBill/Services/RedactionService.cs) does chunking (Gemini Nano has a ~9k-token window),
  merges model and pattern detections, assigns tokens, runs a leak check, and restores tokens locally.

## Run it locally

### 1. Prerequisites
- .NET 10 SDK
- **Desktop Chrome** on a supported device. Open `chrome://flags`, search for **"Gemma 4 for Built-in AI"**, enable it,
  and restart Chrome (this exposes Gemini Nano 4 through the Prompt API). Without it, ClearBill offers pattern-only redaction.
- Optional, to pre-download Gemini Nano: in DevTools console run `await LanguageModel.availability()`, then
  `await LanguageModel.create()` if it says `downloadable`. (Or use the app's **Prepare on-device model** button.)

### 2. Firebase project
1. Create a project at <https://console.firebase.google.com>.
2. **AI Logic** → Get started → choose **Gemini Developer API** (works on the free Spark plan).
3. **Project settings → Your apps → Add app → Web.** Copy the config into
   [`src/ClearBill/wwwroot/js/firebase-config.js`](src/ClearBill/wwwroot/js/firebase-config.js).
4. **App Check** → register the web app with **reCAPTCHA Enterprise**; put the site key in `firebase-config.js`.
   For localhost: run the app once, copy the debug token printed in the browser console, and add it under
   App Check → Apps → ⋮ → *Manage debug tokens*.
5. Make sure the cloud model in `firebase-config.js` (`cloudModelName`) is one your project can use.

### 3. Run
```bash
dotnet run --project src/ClearBill
```
Open the printed `http://localhost:xxxx` URL **in Chrome**. Click **Try a sample → ER visit + EOB**.

## Deploy (Firebase Hosting)
```bash
dotnet publish src/ClearBill -c Release -o publish
firebase deploy --only hosting
```
Add your hosting domain to the reCAPTCHA Enterprise key's allowed domains.

## Sample data
All sample bills in `wwwroot/samples` are **synthetic**. The people, IDs, addresses and providers are fictional, and
phone numbers use the 555 range. The ER sample contains planted problems: a duplicate lab charge, bundled supplies billed
separately, and a balance $790 higher than the EOB's patient responsibility.

## Known limitations
- On-device redaction needs desktop Chrome with Gemini Nano. Elsewhere ClearBill offers **pattern-only** redaction with
  explicit consent, which catches labeled names, IDs, phones, emails, dates of birth and street addresses but is less thorough.
- Street-address patterns also hide the provider's public address. Use **Keep visible** on the review screen.
- PDFs are parsed locally with pdf.js (loaded from a CDN; the file itself is never uploaded), keeping the bill's column
  layout. Scanned PDFs are rendered to images and read by Gemini Nano (first 4 pages).
- Text pasted from a PDF often loses its line breaks. **Tidy layout** restores them with formatting rules, then lets
  Gemini Nano refine the layout on-device. Its output is accepted only if every word and number is unchanged.
- ClearBill is not legal or medical advice.

## License
Apache 2.0. See [LICENSE](LICENSE).
