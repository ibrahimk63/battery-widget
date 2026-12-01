/**
 * BatteryWidget Anonymous Telemetry Worker (Cloudflare Workers - Free Tier: 100k req/day)
 * Receives zero-PII USB HID hardware IDs + HID collection fingerprints from users who opt in,
 * and forwards them to your private Discord channel and GitHub repository_dispatch.
 * Backward compatible with both v1.3.x (no collections) and v1.4.0+ payloads.
 */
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

function formatCollectionTag(col) {
  const up = (col.usagePage || "0x0000").replace(/^0x/i, "");
  const us = (col.usage || "0x0000").replace(/^0x/i, "");
  const ids = [...new Set([...col.outIds, ...col.inIds, ...col.featIds])].slice(0, 4);
  const idPart = ids.length > 0 ? ` ID:${ids.join(",")}` : "";
  return `[${up}:${us} I:${col.maxIn}/O:${col.maxOut}/F:${col.maxFeat}${idPart}]`;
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

      const normalizedCandidates = candidates.map((c) => {
        const collections = normalizeCollections(c.Collections || c.collections);
        const entry = {
          vid: String(c.Vid || c.vid || "0x0000").slice(0, 8),
          pid: String(c.Pid || c.pid || "0x0000").slice(0, 8),
          productName: String(c.ProductName || c.productName || "Unknown").slice(0, 64),
          maxIn: Number(c.MaxIn ?? c.maxIn ?? 0),
          maxOut: Number(c.MaxOut ?? c.maxOut ?? 0),
          maxFeat: Number(c.MaxFeat ?? c.maxFeat ?? 0)
        };
        if (collections.length > 0) {
          entry.collections = collections;
        }
        return entry;
      });

      const lines = normalizedCandidates.map((c) => {
        const base = `• **${c.productName}** — \`${c.vid}:${c.pid}\` (In:${c.maxIn} Out:${c.maxOut} Feat:${c.maxFeat})`;
        if (!Array.isArray(c.collections) || c.collections.length === 0) {
          return base;
        }
        const fp = c.collections.slice(0, 2).map(formatCollectionTag).join(" ");
        return `${base} • \`${fp}\``;
      });

      const webhookUrl = typeof env.DISCORD_WEBHOOK_URL === "string" ? env.DISCORD_WEBHOOK_URL.trim() : "";
      if (!webhookUrl) {
        const envKeys = env && typeof env === "object" ? Object.keys(env).sort() : [];
        return new Response(JSON.stringify({ ok: false, error: "webhook_not_configured", envKeys }), {
          status: 503,
          headers: { "content-type": "application/json" }
        });
      }

      const discordResp = await fetch(webhookUrl, {
        method: "POST",
        headers: {
          "content-type": "application/json",
          "user-agent": "BatteryWidget-Telemetry/1.4"
        },
        body: JSON.stringify({
          embeds: [
            {
              title: "BatteryWidget — Yeni Anonim Cihaz Raporu",
              color: 2278750,
              description: lines.join("\n").slice(0, 4000),
              footer: { text: `v${appVer} • Algılanan cihaz sayısı: ${detectedCount}` },
              timestamp: new Date().toISOString()
            }
          ]
        })
      });

      if (!discordResp.ok) {
        return new Response(JSON.stringify({
          ok: false,
          error: "discord_rejected",
          discordStatus: discordResp.status
        }), {
          status: 502,
          headers: { "content-type": "application/json" }
        });
      }

      let githubDispatched = false;
      const ghToken = typeof env.GITHUB_TOKEN === "string" ? env.GITHUB_TOKEN.trim() : "";
      const ghRepo = typeof env.GITHUB_REPO === "string" && env.GITHUB_REPO.trim()
        ? env.GITHUB_REPO.trim()
        : "ibrahimk63/battery-widget";

      if (ghToken) {
        try {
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
                candidates: normalizedCandidates
              }
            })
          });
          githubDispatched = ghResp.ok;
        } catch {
          githubDispatched = false;
        }
      }

      return new Response(JSON.stringify({
        ok: true,
        count: normalizedCandidates.length,
        delivered: true,
        githubDispatched
      }), {
        status: 200,
        headers: { "content-type": "application/json" }
      });
    } catch {
      return new Response("Bad Request", { status: 400 });
    }
  }
};
