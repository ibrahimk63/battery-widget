import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

/**
 * Merges a validated AI profile proposal into profiles-db.json if not already covered by VID+PID.
 */
export function mergeProposalIntoDb(db, proposal, nowIso = new Date().toISOString()) {
  const workingDb = structuredClone(db ?? { schemaVersion: 1, updatedAt: "", profiles: [] });
  if (!Array.isArray(workingDb.profiles))
    workingDb.profiles = [];

  const prof = proposal?.profile ?? proposal;
  if (!prof || typeof prof !== "object")
    return { db: workingDb, added: false };

  const targetVid = String(prof.vendorIdHex ?? "").toLowerCase();
  const targetPids = new Set(
    (Array.isArray(prof.productIdsHex) ? prof.productIdsHex : []).map((p) => String(p).toLowerCase())
  );

  const exists = workingDb.profiles.some((p) => {
    if (String(p.vendorIdHex ?? "").toLowerCase() !== targetVid)
      return false;
    const pids = Array.isArray(p.productIdsHex) ? p.productIdsHex : [];
    if (pids.length === 0)
      return true;
    return pids.some((x) => targetPids.has(String(x).toLowerCase()));
  });

  if (exists)
    return { db: workingDb, added: false };

  workingDb.profiles.push(prof);
  workingDb.updatedAt = nowIso;
  return { db: workingDb, added: true };
}

/**
 * Formats the Turkish + English Pull Request markdown body for a verified AI-discovered device profile.
 */
export function buildPrBodyMarkdown(proposal) {
  const prof = proposal?.profile ?? {};
  const links = Array.isArray(proposal?.sourceUrls) && proposal.sourceUrls.length > 0
    ? proposal.sourceUrls.map((u) => `- ${u}`).join("\n")
    : "- Kaynak bağlantısı belirtilmedi";
  const issueLine = proposal?.issueNumber ? `\n- **İlgili Issue:** #${proposal.issueNumber}` : "";

  return [
    "## AI Destekli Otonom Cihaz Profili Önerisi",
    "",
    `Bu Pull Request, açık kaynak topluluk verilerinden **GitHub Models (${proposal?.model || "gpt-4o"})** ile çıkarılmış ve \`dotnet test\` doğrulamasından geçmiş yeni bir cihaz profili içerir.`,
    "",
    `- **Cihaz:** ${prof.name ?? "Unknown"} (\`${proposal?.vid ?? prof.vendorIdHex}:${proposal?.pid ?? ""}\`)`,
    `- **Kategori:** ${prof.category ?? "Other"}`,
    `- **Güven Düzeyi:** \`${proposal?.confidence ?? "medium"}\`${issueLine}`,
    `- **Teknik Gerekçe:** ${proposal?.reason || "-"}`,
    "",
    "### Doğrulanan Açık Kaynak Kanıtları",
    links,
    "",
    "### Eklenecek Profil (`profiles-db.json`)",
    "```json",
    JSON.stringify(prof, null, 2),
    "```",
    "",
    "> **Tek tıkla Merge** ettiğinizde değişiklik `main` dalına geçer ve kullanıcılar 24 saat içinde otomatik güncelleme alır."
  ].join("\n");
}

function main() {
  const [command, arg1, arg2] = process.argv.slice(2);
  if (command === "merge-profile" && arg1 && arg2) {
    const dbPath = path.resolve(arg1);
    const propPath = path.resolve(arg2);
    const db = JSON.parse(fs.readFileSync(dbPath, "utf8"));
    const prop = JSON.parse(fs.readFileSync(propPath, "utf8"));
    const res = mergeProposalIntoDb(db, prop);
    if (res.added) {
      fs.writeFileSync(dbPath, JSON.stringify(res.db, null, 2) + "\n", "utf8");
    }
    return;
  }

  if (command === "build-pr-body" && arg1 && arg2) {
    const prop = JSON.parse(fs.readFileSync(path.resolve(arg1), "utf8"));
    const markdown = buildPrBodyMarkdown(prop);
    fs.writeFileSync(path.resolve(arg2), markdown + "\n", "utf8");
    return;
  }

  console.error("Usage: pr_proposal_helper.mjs <merge-profile|build-pr-body> <arg1> <arg2>");
  process.exit(1);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main();
}
