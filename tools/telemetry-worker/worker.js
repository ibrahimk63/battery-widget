/**
 * BatteryWidget Anonymous Telemetry Worker (Cloudflare Workers - Free Tier: 100k req/day)
 * Receives zero-PII USB HID hardware IDs + HID collection fingerprints from opted-in clients.
 * Globally deduplicates against non-battery noise, profiles-db.json, open & closed GitHub Issues,
 * and recent dispatches. Never posts raw incoming reports to Discord; only forwards genuinely
 * new unknown devices to GitHub repository_dispatch so Discord is notified once per new discovery.
 */

const REGISTRY_CACHE_TTL_MS = 10 * 60 * 1000;
const RECENT_DISPATCH_TTL_MS = 15 * 60 * 1000;
const EDGE_CACHE_URL = "https://battery-widget-internal.cache/known-registry-v1";

let isolateRegistryCache = {
  repo: "",
  expiresAt: 0,
  data: null
};

const recentDispatched = new Map();

export function resetWorkerCachesForTest() {
  isolateRegistryCache = { repo: "", expiresAt: 0, data: null };
  recentDispatched.clear();
}

function normalizeHex4(raw) {
  const clean = String(raw || "").trim().replace(/^0x/i, "");
  const num = Number.parseInt(clean, 16);
  if (!Number.isFinite(num) || num < 0 || num > 0xFFFF) {
    return "0x0000";
  }
  return `0x${num.toString(16).toUpperCase().padStart(4, "0")}`;
}

function sanitizeIds(arr) {
  if (!Array.isArray(arr)) return [];
  return arr
    .map((n) => Number(n))
    .filter((n) => Number.isInteger(n) && n >= 0 && n <= 255)
    .slice(0, 8);
}

function normalizeCollections(rawCollections) {
  if (!Array.isArray(rawCollections)) return [];
  return rawCollections.slice(0, 6).map((col) => ({
    usagePage: String(col?.UsagePageHex || col?.usagePageHex || col?.usagePage || "").slice(0, 8),
    usage: String(col?.UsageHex || col?.usageHex || col?.usage || "").slice(0, 8),
    maxIn: Number(col?.MaxIn ?? col?.maxIn ?? 0),
    maxOut: Number(col?.MaxOut ?? col?.maxOut ?? 0),
    maxFeat: Number(col?.MaxFeat ?? col?.maxFeat ?? 0),
    inIds: sanitizeIds(col?.InReportIds || col?.inReportIds || col?.inIds),
    outIds: sanitizeIds(col?.OutReportIds || col?.outReportIds || col?.outIds),
    featIds: sanitizeIds(col?.FeatReportIds || col?.featReportIds || col?.featIds)
  }));
}

export function isNonBatteryNoise(vid, pid, productName) {
  const v = normalizeHex4(vid);
  const p = normalizeHex4(pid);
  if (v === "0x00FF" || v === "0x048D") return true;
  if (v === "0x1532" && p === "0x006E") return true;

  const name = String(productName || "");
  if (v === "0x30FA" && !/(wireless|2\.4g|receiver|dongle|bluetooth)/i.test(name)) {
    return true;
  }

  if (!name) return false;
  return /(Virtual Multitouch|Virtual HID|ITE Device|MYSTIC LIGHT|AURA LED|HIDI2C|I2C HID|Precision Touchpad|ELAN Touchpad|Synaptics|ASUS AURA|GIGABYTE RGB|NZXT Hue|Lighting Node|DeathAdder Essential)/i.test(name);
}

async function fetchKnownRegistryFromOrigin(ghRepo, ghToken) {
  const exactPairs = new Set();
  const wildcardVids = new Set();
  const trackedIssuePairs = new Set();

  try {
    const dbResp = await fetch(`https://raw.githubusercontent.com/${ghRepo}/main/profiles-db.json`, {
      headers: { "user-agent": "BatteryWidget-Telemetry/1.4" }
    });
    if (dbResp && dbResp.ok) {
      const db = await dbResp.json();
      const profiles = Array.isArray(db?.profiles) ? db.profiles : [];
      for (const prof of profiles) {
        const vid = normalizeHex4(prof?.vendorIdHex || prof?.VendorIdHex);
        if (vid === "0x0000") continue;
        const pids = Array.isArray(prof?.productIdsHex || prof?.ProductIdsHex)
          ? (prof.productIdsHex || prof.ProductIdsHex)
          : [];
        if (pids.length === 0) {
          wildcardVids.add(vid);
        } else {
          for (const rawPid of pids) {
            const pid = normalizeHex4(rawPid);
            exactPairs.add(`${vid}:${pid}`);
          }
        }
      }
    }
  } catch {
    // Proceed even if profiles-db fetch temporarily fails
  }

  try {
    const headers = {
      "accept": "application/vnd.github+json",
      "user-agent": "BatteryWidget-Telemetry/1.4",
      "x-github-api-version": "2022-11-28"
    };
    if (ghToken) {
      headers.authorization = `Bearer ${ghToken}`;
    }

    for (let page = 1; page <= 3; page++) {
      const url = `https://api.github.com/repos/${ghRepo}/issues?labels=unknown-device&state=all&per_page=100&page=${page}`;
      const issResp = await fetch(url, { headers });
      if (!issResp || !issResp.ok) break;
      const issues = await issResp.json();
      if (!Array.isArray(issues) || issues.length === 0) break;

      for (const issue of issues) {
        const title = String(issue?.title || "");
        const matches = title.matchAll(/\b(?:0x)?([0-9A-Fa-f]{4})[:\-](?:0x)?([0-9A-Fa-f]{4})\b/g);
        for (const m of matches) {
          trackedIssuePairs.add(`${normalizeHex4(m[1])}:${normalizeHex4(m[2])}`);
        }
      }

      if (issues.length < 100) break;
    }
  } catch {
    // Proceed even if GitHub issues API temporarily fails
  }

  return {
    exactPairs: [...exactPairs],
    wildcardVids: [...wildcardVids],
    trackedIssuePairs: [...trackedIssuePairs]
  };
}

async function loadKnownRegistry(ghRepo, ghToken) {
  const now = Date.now();
  if (isolateRegistryCache.data && isolateRegistryCache.repo === ghRepo && isolateRegistryCache.expiresAt > now) {
    return isolateRegistryCache.data;
  }

  const edgeCache = typeof caches !== "undefined" && caches?.default ? caches.default : null;
  const cacheKey = `${EDGE_CACHE_URL}?repo=${encodeURIComponent(ghRepo)}`;

  if (edgeCache) {
    try {
      const cachedResp = await edgeCache.match(cacheKey);
      if (cachedResp) {
        const parsed = await cachedResp.json();
        const wrapped = {
          exactPairs: new Set(parsed.exactPairs || []),
          wildcardVids: new Set(parsed.wildcardVids || []),
          trackedIssuePairs: new Set(parsed.trackedIssuePairs || [])
        };
        isolateRegistryCache = { repo: ghRepo, expiresAt: now + REGISTRY_CACHE_TTL_MS, data: wrapped };
        return wrapped;
      }
    } catch {
      // Ignore edge cache read error
    }
  }

  const raw = await fetchKnownRegistryFromOrigin(ghRepo, ghToken);
  const wrapped = {
    exactPairs: new Set(raw.exactPairs),
    wildcardVids: new Set(raw.wildcardVids),
    trackedIssuePairs: new Set(raw.trackedIssuePairs)
  };
  isolateRegistryCache = { repo: ghRepo, expiresAt: now + REGISTRY_CACHE_TTL_MS, data: wrapped };

  if (edgeCache) {
    try {
      await edgeCache.put(
        cacheKey,
        new Response(JSON.stringify(raw), {
          headers: {
            "content-type": "application/json",
            "cache-control": `public, max-age=${Math.floor(REGISTRY_CACHE_TTL_MS / 1000)}`
          }
        })
      );
    } catch {
      // Ignore edge cache write error
    }
  }

  return wrapped;
}

function pruneRecentDispatched(now) {
  for (const [key, expiresAt] of recentDispatched.entries()) {
    if (expiresAt <= now) {
      recentDispatched.delete(key);
    }
  }
}

export default {
  async fetch(request, env) {
    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204 });
    }
    if (request.method !== "POST") {
      return new Response("Method Not Allowed", { status: 405 });
    }

    try {
      const text = await request.text();
      if (!text || text.length > 32768) {
        return new Response("Invalid payload size", { status: 400 });
      }

      const payload = JSON.parse(text);
      const candidates = Array.isArray(payload.UnknownHidCandidates || payload.unknownHidCandidates)
        ? (payload.UnknownHidCandidates || payload.unknownHidCandidates).slice(0, 15)
        : [];

      if (candidates.length === 0) {
        return new Response(JSON.stringify({ ok: true, skipped: "no_unknown_candidates" }), {
          status: 200,
          headers: { "content-type": "application/json" }
        });
      }

      const appVer = String(payload.AppVersion || payload.appVersion || "unknown").slice(0, 20);
      const detectedCount = Number(payload.DetectedDeviceCount ?? payload.detectedDeviceCount ?? 0);

      const dedupedByKey = new Map();
      for (const c of candidates) {
        const vid = normalizeHex4(c.Vid || c.vid);
        const pid = normalizeHex4(c.Pid || c.pid);
        if (vid === "0x0000") continue;
        const key = `${vid}:${pid}`;
        if (dedupedByKey.has(key)) continue;

        const collections = normalizeCollections(c.Collections || c.collections);
        const entry = {
          vid,
          pid,
          productName: String(c.ProductName || c.productName || "Unknown").slice(0, 64),
          maxIn: Number(c.MaxIn ?? c.maxIn ?? 0),
          maxOut: Number(c.MaxOut ?? c.maxOut ?? 0),
          maxFeat: Number(c.MaxFeat ?? c.maxFeat ?? 0)
        };
        if (collections.length > 0) {
          entry.collections = collections;
        }
        dedupedByKey.set(key, entry);
      }

      const normalizedCandidates = [...dedupedByKey.values()];
      const ghToken = typeof env?.GITHUB_TOKEN === "string" ? env.GITHUB_TOKEN.trim() : "";
      const ghRepo = typeof env?.GITHUB_REPO === "string" && env.GITHUB_REPO.trim()
        ? env.GITHUB_REPO.trim()
        : "ibrahimk63/battery-widget";

      const now = Date.now();
      pruneRecentDispatched(now);
      const registry = await loadKnownRegistry(ghRepo, ghToken);

      const brandNewCandidates = normalizedCandidates.filter((c) => {
        if (isNonBatteryNoise(c.vid, c.pid, c.productName)) return false;
        const key = `${c.vid}:${c.pid}`;
        if (registry.exactPairs.has(key) || registry.wildcardVids.has(c.vid)) return false;
        if (registry.trackedIssuePairs.has(key)) return false;
        if (recentDispatched.has(key)) return false;
        return true;
      });

      if (brandNewCandidates.length === 0) {
        return new Response(JSON.stringify({
          ok: true,
          skipped: "all_known_or_already_tracked",
          receivedCount: normalizedCandidates.length,
          dispatchedCount: 0,
          githubDispatched: false
        }), {
          status: 200,
          headers: { "content-type": "application/json" }
        });
      }

      if (!ghToken) {
        return new Response(JSON.stringify({
          ok: false,
          error: "github_token_not_configured"
        }), {
          status: 503,
          headers: { "content-type": "application/json" }
        });
      }

      const ghResp = await fetch(`https://api.github.com/repos/${ghRepo}/dispatches`, {
        method: "POST",
        headers: {
          "authorization": `Bearer ${ghToken}`,
          "accept": "application/vnd.github+json",
          "content-type": "application/json",
          "user-agent": "BatteryWidget-Telemetry/1.4",
          "x-github-api-version": "2022-11-28"
        },
        body: JSON.stringify({
          event_type: "unknown_device_report",
          client_payload: {
            appVersion: appVer,
            detectedCount,
            candidates: brandNewCandidates
          }
        })
      });

      if (!ghResp || !ghResp.ok) {
        return new Response(JSON.stringify({
          ok: false,
          error: "github_dispatch_failed",
          githubStatus: ghResp?.status ?? 0
        }), {
          status: 502,
          headers: { "content-type": "application/json" }
        });
      }

      for (const c of brandNewCandidates) {
        recentDispatched.set(`${c.vid}:${c.pid}`, now + RECENT_DISPATCH_TTL_MS);
      }

      return new Response(JSON.stringify({
        ok: true,
        count: brandNewCandidates.length,
        delivered: true,
        githubDispatched: true
      }), {
        status: 200,
        headers: { "content-type": "application/json" }
      });
    } catch {
      return new Response("Bad Request", { status: 400 });
    }
  }
};
