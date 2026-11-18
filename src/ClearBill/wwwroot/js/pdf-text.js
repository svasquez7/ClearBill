// ClearBill: read PDFs locally with pdf.js, keeping the bill's visual layout.
// The PDF is parsed in this browser; it is never uploaded anywhere.

const PDFJS = "https://cdn.jsdelivr.net/npm/pdfjs-dist@4.10.38/build";
let pdfjsLib;
let currentDoc;

async function lib() {
  if (!pdfjsLib) {
    pdfjsLib = await import(`${PDFJS}/pdf.min.mjs`);
    pdfjsLib.GlobalWorkerOptions.workerSrc = `${PDFJS}/pdf.worker.min.mjs`;
  }
  return pdfjsLib;
}

function base64ToBytes(b64) {
  const bin = atob(b64);
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  return bytes;
}

/** Loads a PDF and returns { text, pageCount }. text is "" for scanned (image-only) PDFs. */
export async function loadPdf(base64) {
  const pdfjs = await lib();
  if (currentDoc) await currentDoc.destroy();
  currentDoc = await pdfjs.getDocument({ data: base64ToBytes(base64) }).promise;

  const pages = [];
  for (let i = 1; i <= currentDoc.numPages; i++) {
    const page = await currentDoc.getPage(i);
    const content = await page.getTextContent();
    pages.push(layoutPage(content.items));
  }
  return { text: pages.filter((p) => p.trim()).join("\n\n").trim(), pageCount: currentDoc.numPages };
}

/** Renders one page of the loaded PDF to PNG (base64), for on-device reading of scanned bills. */
export async function renderPdfPage(pageNumber, scale = 2) {
  const page = await currentDoc.getPage(pageNumber);
  const viewport = page.getViewport({ scale });
  const canvas = document.createElement("canvas");
  canvas.width = Math.ceil(viewport.width);
  canvas.height = Math.ceil(viewport.height);
  const ctx = canvas.getContext("2d");
  ctx.fillStyle = "#fff";
  ctx.fillRect(0, 0, canvas.width, canvas.height);
  await page.render({ canvasContext: ctx, viewport }).promise;
  return canvas.toDataURL("image/png").split(",")[1];
}

/**
 * Shrinks a photo so its longest side is at most maxSide pixels (keeps small images untouched).
 * Phone photos are often 4000px+, which makes on-device reading slow. Runs entirely in the browser.
 * Returns { base64, mimeType, width, height, scaled }.
 */
export async function prepareImage(base64, mimeType, maxSide = 2000) {
  const blob = new Blob([base64ToBytes(base64)], { type: mimeType });
  const bitmap = await createImageBitmap(blob, { imageOrientation: "from-image" });
  const { width, height } = bitmap;
  const scale = Math.min(1, maxSide / Math.max(width, height));
  if (scale >= 1) {
    bitmap.close?.();
    return { base64, mimeType, width, height, scaled: false };
  }

  const w = Math.round(width * scale);
  const h = Math.round(height * scale);
  const canvas = document.createElement("canvas");
  canvas.width = w;
  canvas.height = h;
  const ctx = canvas.getContext("2d");
  ctx.fillStyle = "#fff";
  ctx.fillRect(0, 0, w, h);
  ctx.imageSmoothingQuality = "high";
  ctx.drawImage(bitmap, 0, 0, w, h);
  bitmap.close?.();
  return {
    base64: canvas.toDataURL("image/jpeg", 0.92).split(",")[1],
    mimeType: "image/jpeg",
    width: w,
    height: h,
    scaled: true,
  };
}

/** Rebuilds text lines from positioned text runs so table columns stay aligned. */
function layoutPage(items) {
  const runs = items
    .filter((it) => typeof it.str === "string" && it.str.length > 0)
    .map((it) => ({
      str: it.str,
      x: it.transform[4],
      y: it.transform[5],
      w: it.width || 0,
      h: Math.abs(it.transform[3]) || it.height || 10,
    }));
  if (!runs.some((r) => r.str.trim())) return "";

  // Typical character width on this page, used to turn x positions into text columns.
  const perChar = runs
    .filter((r) => r.w > 0 && r.str.trim().length > 0)
    .map((r) => r.w / r.str.length)
    .sort((a, b) => a - b);
  const charW = perChar.length ? perChar[Math.floor(perChar.length / 2)] : 5;
  const minX = Math.min(...runs.map((r) => r.x));

  // Group runs into lines (PDF y grows upward, so sort top to bottom).
  runs.sort((a, b) => b.y - a.y || a.x - b.x);
  const lines = [];
  for (const r of runs) {
    const last = lines[lines.length - 1];
    if (last && Math.abs(last.y - r.y) < Math.max(2, Math.min(last.h, r.h) * 0.5)) last.runs.push(r);
    else lines.push({ y: r.y, h: r.h, runs: [r] });
  }

  const out = [];
  let prevY = null;
  for (const line of lines) {
    line.runs.sort((a, b) => a.x - b.x);
    let s = "";
    let prevEnd = null;
    for (const r of line.runs) {
      const col = Math.round((r.x - minX) / charW);
      if (col > s.length + 1) {
        s += " ".repeat(Math.min(col - s.length, 80));
      } else if (prevEnd !== null && r.x - prevEnd > charW * 0.25 && !s.endsWith(" ") && !r.str.startsWith(" ")) {
        s += " ";
      }
      s += r.str;
      prevEnd = r.x + r.w;
    }
    if (!s.trim()) continue;
    if (prevY !== null && prevY - line.y > line.h * 2.2) out.push(""); // paragraph gap
    out.push(s.trimEnd());
    prevY = line.y;
  }
  return out.join("\n");
}
