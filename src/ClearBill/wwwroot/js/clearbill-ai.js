// ClearBill: Firebase AI Logic hybrid inference layer.
// Called from C# through IJSRuntime (see Services/HybridAiClient.cs).
//
// Privacy design:
//   * Detecting personal identifiers and reading photos of bills run ONLY_ON_DEVICE (Gemini Nano in Chrome).
//     If no on-device model is available, these calls throw and nothing is sent anywhere ("fail closed").
//   * Analysis and letter drafting run ONLY_IN_CLOUD and only ever receive redacted text.
//   * The token map that turns [PATIENT_1] back into a real name lives in C# memory in the browser.

// Load the config with the same ?v=<build> tag this module was loaded with, so it is never a stale cached copy.
const {
  FIREBASE_SDK_VERSION,
  firebaseConfig,
  appCheckSiteKey,
  cloudModelName,
  fallbackCloudModelName,
  cloudAttemptTimeoutMs,
} = await import(`./firebase-config.js${new URL(import.meta.url).search}`);

const cdn = (name) => `https://www.gstatic.com/firebasejs/${FIREBASE_SDK_VERSION}/${name}.js`;
const { initializeApp } = await import(cdn("firebase-app"));
const { getAI, getGenerativeModel, GoogleAIBackend, InferenceMode, Schema } = await import(cdn("firebase-ai"));
const { initializeAppCheck, ReCaptchaEnterpriseProvider } = await import(cdn("firebase-app-check"));

const app = initializeApp(firebaseConfig);

// App Check (required by Firebase AI Logic). Debug token on localhost; register it in the console.
if (["localhost", "127.0.0.1"].includes(location.hostname)) {
  self.FIREBASE_APPCHECK_DEBUG_TOKEN = true;
}
if (appCheckSiteKey && appCheckSiteKey !== "REPLACE_ME") {
  initializeAppCheck(app, {
    provider: new ReCaptchaEnterpriseProvider(appCheckSiteKey),
    isTokenAutoRefreshEnabled: true,
  });
} else {
  console.warn("[ClearBill] App Check site key not set; cloud calls will fail if App Check enforcement is on.");
}

const ai = getAI(app, { backend: new GoogleAIBackend() });

// ---------------------------------------------------------------- prompts

const ENTITY_TYPES = ["PERSON_NAME", "ADDRESS", "DATE_OF_BIRTH", "PHONE", "EMAIL", "ID_NUMBER", "SSN"];

const REDACTION_SYSTEM = `You are a privacy filter for medical bills and insurance Explanation of Benefits (EOB) documents.
List every piece of text that identifies the PATIENT, GUARANTOR, SUBSCRIBER or their family:
- PERSON_NAME: their names, in every form that appears (e.g. "Jordan A. Reyes", "REYES, JORDAN A").
- ADDRESS: their street address, apartment, and city/state/ZIP if it is their home address.
- DATE_OF_BIRTH: their date of birth.
- PHONE and EMAIL: their phone numbers and email addresses.
- ID_NUMBER: member IDs, subscriber IDs, account numbers, policy and group numbers, claim numbers, medical record numbers.
- SSN: social security numbers.
Do NOT list: doctor or clinician names, hospital/clinic/insurer names and addresses, billing office phone numbers,
dates of service, procedure codes (CPT/HCPCS), descriptions, or dollar amounts. Those are needed to analyze the bill.
Copy each item EXACTLY as it appears in the text. If there are none, return an empty list.`;

const TIDY_SYSTEM = `You restore the layout of text copied from a PDF medical bill or insurance Explanation of Benefits,
where the line breaks were lost. Put each labeled field, each charge line and each table row on its own line,
and align table columns with spaces. Never change, add, remove or reorder any word, number or symbol:
only change spaces and line breaks. Output only the restored text, with no commentary and no code fences.`;

const TRANSCRIBE_PROMPT = `Transcribe all text in this image of a medical bill or insurance statement exactly as written.
Keep the line structure and table columns (use spaces to align). Do not summarize, correct or add anything.`;

const ANALYSIS_INSTRUCTIONS = `You are a patient advocate who reviews US medical bills. Personal identifiers in the documents
were replaced with tokens like [PERSON_1] or [ID_2] on the patient's device. Keep any token you mention exactly as written,
and never guess what it stands for.

Review the bill (and the EOB, if provided) and return JSON with:
- summary: 2-4 plain-English sentences: what the visit was, what was charged, and what the patient is being asked to pay.
- lineItems: one entry per charge line, with date, code, description, amount (as printed) and plainEnglish (one short sentence a non-expert understands).
- issues: likely problems worth questioning, most important first. Look for duplicate charges, the bill asking for more than the EOB's
  "patient responsibility", charges the EOB denied as included/bundled or duplicate that still appear as owed, codes billed together that
  normally are not (unbundling), unusually high levels of service, and self-pay/uninsured rights (e.g. good faith estimates, discounts).
  severity is high (likely money owed back to the patient), medium (worth asking), or low (informational). estimatedSavings is a dollar
  string like "$790.00" or "" if unknown. Only report issues supported by the documents; do not invent facts.
- questionsToAsk: 3-6 specific questions the patient should ask the billing office or insurer.`;

// ---------------------------------------------------------------- schemas

const entitySchema = Schema.object({
  properties: {
    entities: Schema.array({
      items: Schema.object({
        properties: {
          text: Schema.string(),
          type: Schema.enumString({ enum: ENTITY_TYPES }),
        },
      }),
    }),
  },
});

const analysisSchema = Schema.object({
  properties: {
    summary: Schema.string(),
    lineItems: Schema.array({
      items: Schema.object({
        properties: {
          date: Schema.string(),
          code: Schema.string(),
          description: Schema.string(),
          amount: Schema.string(),
          plainEnglish: Schema.string(),
        },
      }),
    }),
    issues: Schema.array({
      items: Schema.object({
        properties: {
          severity: Schema.enumString({ enum: ["high", "medium", "low"] }),
          title: Schema.string(),
          detail: Schema.string(),
          estimatedSavings: Schema.string(),
        },
      }),
    }),
    questionsToAsk: Schema.array({ items: Schema.string() }),
  },
});

// ---------------------------------------------------------------- models
// A model's configuration lasts for the lifetime of the instance, so each job gets its own instance.

const textIO = {
  expectedInputs: [{ type: "text", languages: ["en"] }],
  expectedOutputs: [{ type: "text", languages: ["en"] }],
};

let entityModel, transcribeModel, tidyModel, analysisModel, letterModel;

function getTidyModel() {
  return (tidyModel ??= getGenerativeModel(ai, {
    mode: InferenceMode.ONLY_ON_DEVICE, // raw bill text contains PHI, so it is only reformatted locally
    onDeviceParams: {
      createOptions: {
        ...textIO,
        initialPrompts: [{ role: "system", content: [{ type: "text", value: TIDY_SYSTEM }] }],
      },
    },
  }));
}

function getEntityModel() {
  return (entityModel ??= getGenerativeModel(ai, {
    mode: InferenceMode.ONLY_ON_DEVICE, // privacy firewall: never falls back to the cloud
    onDeviceParams: {
      createOptions: {
        ...textIO,
        initialPrompts: [{ role: "system", content: [{ type: "text", value: REDACTION_SYSTEM }] }],
      },
      promptOptions: { responseConstraint: entitySchema },
    },
  }));
}

function getTranscribeModel() {
  return (transcribeModel ??= getGenerativeModel(ai, {
    mode: InferenceMode.ONLY_ON_DEVICE, // the raw photo contains PHI, so it is read locally only
    onDeviceParams: {
      createOptions: {
        expectedInputs: [{ type: "text", languages: ["en"] }, { type: "image" }],
        expectedOutputs: [{ type: "text", languages: ["en"] }],
      },
    },
  }));
}

// Cloud models are cached per model name so we can fall back to another model when one is overloaded.
analysisModel = new Map();
letterModel = new Map();

function getAnalysisModel(name) {
  if (!analysisModel.has(name)) {
    analysisModel.set(name, getGenerativeModel(ai, {
      mode: InferenceMode.ONLY_IN_CLOUD, // only redacted text reaches this model
      inCloudParams: {
        model: name,
        generationConfig: {
          responseMimeType: "application/json",
          responseSchema: analysisSchema,
          temperature: 0.2,
        },
      },
    }));
  }
  return analysisModel.get(name);
}

function getLetterModel(name) {
  if (!letterModel.has(name)) {
    letterModel.set(name, getGenerativeModel(ai, {
      mode: InferenceMode.ONLY_IN_CLOUD,
      inCloudParams: { model: name, generationConfig: { temperature: 0.4 } },
    }));
  }
  return letterModel.get(name);
}

async function run(model, request, expectedSource, modelName) {
  const result = await model.generateContent(request);
  const response = result.response;
  return {
    text: response.text(),
    // inferenceSource is reported by JS SDK >= 12.5.0
    source: String(response.inferenceSource ?? expectedSource),
    model: modelName ?? null,
  };
}

// ---------------------------------------------------------------- cloud resilience

const TRANSIENT = /\[(429|500|502|503|504)\b|high demand|overloaded|UNAVAILABLE|RESOURCE_EXHAUSTED|try again later/i;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

class TimeoutError extends Error {}

function withTimeout(promise, ms) {
  let timer;
  const timeout = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new TimeoutError(`No response within ${Math.round(ms / 1000)}s`)), ms);
  });
  return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
}

/**
 * Calls a cloud model, retrying transient overload errors with backoff, then falling back to a second model.
 * statusRef (optional) receives human-readable progress via OnStatus(message).
 */
async function runCloud(getModel, request, statusRef) {
  const say = (msg) => statusRef?.invokeMethodAsync("OnStatus", msg);
  const models = [...new Set([cloudModelName, fallbackCloudModelName].filter(Boolean))];
  const delays = [1500, 4000]; // two retries per model
  let lastError;

  const timeoutMs = cloudAttemptTimeoutMs ?? 45000;

  for (const [m, name] of models.entries()) {
    if (m > 0) say(`${models[m - 1]} didn't answer; switching to ${name}…`);
    for (let attempt = 0; attempt <= delays.length; attempt++) {
      try {
        const result = await withTimeout(run(getModel(name), request, "IN_CLOUD", name), timeoutMs);
        // Return the exact prompt text that went to the cloud, so the UI can show it verbatim.
        return { ...result, sent: typeof request === "string" ? request : JSON.stringify(request) };
      } catch (err) {
        lastError = err;
        if (err instanceof TimeoutError) {
          console.warn(`[ClearBill] ${name} gave no response within ${timeoutMs / 1000}s`);
          break; // a hung model is unlikely to recover in seconds: go straight to the next model
        }
        if (!TRANSIENT.test(String(err?.message ?? err))) throw err; // real errors (App Check, bad request) surface immediately
        if (attempt < delays.length) {
          say(`The model is busy right now; retrying in ${Math.round(delays[attempt] / 1000)}s (attempt ${attempt + 2} of ${delays.length + 1})…`);
          await sleep(delays[attempt] * (0.8 + Math.random() * 0.4));
        }
      }
    }
  }
  throw new Error(
    "Gemini is busy or not responding right now (tried " + models.join(" and ") + "). Please try again in a minute. " +
      "Your redacted bill is still here, so nothing needs to be redone. Details: " + (lastError?.message ?? lastError)
  );
}

// ---------------------------------------------------------------- "Ask about this charge" (true hybrid)
// PREFER_ON_DEVICE: Gemini Nano answers when available (fast, works offline); otherwise the SDK falls back to the
// cloud automatically. Only redacted context is ever put in the prompt, so either path is safe.

let askModel;

function getAskModel() {
  return (askModel ??= getGenerativeModel(ai, {
    mode: InferenceMode.PREFER_ON_DEVICE,
    inCloudParams: { model: cloudModelName, generationConfig: { temperature: 0.3, maxOutputTokens: 500 } },
    onDeviceParams: { createOptions: textIO },
  }));
}

/**
 * Streams an answer. sinkRef receives OnChunk(text), OnStatus(message) and OnReset() (before a retry).
 * Returns { text, source, model, sent } where sent is the prompt only if it went to the cloud.
 */
export async function askAboutBill(prompt, sinkRef) {
  const model = getAskModel();
  const delays = [1500, 4000];
  const streamTimeoutMs = (cloudAttemptTimeoutMs ?? 45000) * 2;
  let lastError;

  for (let attempt = 0; attempt <= delays.length; attempt++) {
    try {
      return await withTimeout(
        (async () => {
          const result = await model.generateContentStream(prompt);
          let text = "";
          for await (const chunk of result.stream) {
            const piece = typeof chunk.text === "function" ? chunk.text() : "";
            if (piece) {
              text += piece;
              sinkRef?.invokeMethodAsync("OnChunk", piece);
            }
          }
          const response = await result.response;
          const source = String(response.inferenceSource ?? "UNKNOWN");
          const inCloud = /CLOUD/i.test(source);
          return {
            text: text || response.text(),
            source,
            model: inCloud ? cloudModelName : "Gemini Nano",
            sent: inCloud ? prompt : null,
          };
        })(),
        streamTimeoutMs
      );
    } catch (err) {
      lastError = err;
      const transient = err instanceof TimeoutError || TRANSIENT.test(String(err?.message ?? err));
      if (!transient || attempt === delays.length) break;
      sinkRef?.invokeMethodAsync("OnReset");
      sinkRef?.invokeMethodAsync("OnStatus", `Busy right now; retrying in ${Math.round(delays[attempt] / 1000)}s…`);
      await sleep(delays[attempt]);
    }
  }
  if (typeof navigator !== "undefined" && navigator.onLine === false) {
    throw new Error("You're offline and this browser has no on-device model, so this can't be answered until you reconnect.");
  }
  throw new Error("Couldn't get an answer right now. Please try again. " + (lastError?.message ?? lastError));
}

// ---------------------------------------------------------------- exports for C#

/** "available" | "downloadable" | "downloading" | "unavailable" | "unsupported" */
export async function onDeviceAvailability() {
  if (typeof LanguageModel === "undefined") return "unsupported";
  try {
    return await LanguageModel.availability(textIO);
  } catch {
    return "unavailable";
  }
}

/** Must be called from a user gesture (button click). Reports download progress 0..1 to C#. */
export async function prepareOnDevice(progressRef) {
  const report = (fraction) => progressRef?.invokeMethodAsync("OnProgress", fraction);
  const model = getEntityModel();
  // All model work goes through Firebase AI Logic (hackathon rule); requires firebase@12.14.0+.
  await model.initializeDeviceModel(report);
  return await onDeviceAvailability();
}

export function detectEntities(chunk) {
  const prompt = `List the personal identifiers in this document excerpt.\n\n"""\n${chunk}\n"""`;
  return run(getEntityModel(), prompt, "ON_DEVICE");
}

export function tidyLayout(chunk) {
  return run(getTidyModel(), `Restore the layout of this text:\n\n${chunk}`, "ON_DEVICE");
}

export function transcribeImage(base64, mimeType) {
  const imagePart = { type: "inlineData", inlineData: { data: base64, mimeType } };
  return run(getTranscribeModel(), [TRANSCRIBE_PROMPT, imagePart], "ON_DEVICE");
}

export function analyzeBill(redactedBill, redactedEob, todayIso, statusRef) {
  const prompt = `${ANALYSIS_INSTRUCTIONS}

Today's date: ${todayIso}

=== BILL (redacted) ===
${redactedBill}

=== EOB (redacted) ===
${redactedEob?.trim() ? redactedEob : "(none provided)"}`;
  return runCloud(getAnalysisModel, prompt, statusRef);
}

export function draftLetter(redactedBill, redactedEob, analysisJson, todayIso, statusRef) {
  const prompt = `Write a firm, polite billing dispute letter from the patient to the provider's billing office.

Rules:
- Personal details were replaced with tokens like [PERSON_1], [ADDRESS_1], [ID_1]. Use those tokens wherever the patient's
  name, address or account number belong. Do not invent personal details and do not explain the tokens.
- Date the letter ${todayIso}. Address it to the billing office named on the bill.
- Reference the account number token, date of service, and each disputed line by code and amount.
- Ask for specific corrections, an itemized corrected statement, and that the account not go to collections while under review.
- Plain text only, no markdown. Under 350 words.

=== BILL (redacted) ===
${redactedBill}

=== EOB (redacted) ===
${redactedEob?.trim() ? redactedEob : "(none provided)"}

=== ISSUES FOUND (JSON) ===
${analysisJson}`;
  return runCloud(getLetterModel, prompt, statusRef);
}
