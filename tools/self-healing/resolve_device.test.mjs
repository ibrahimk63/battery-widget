import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  inferCategory,
  isCoveredInDatabase,
  isNonBatteryNoise,
  matchKnownFamily,
  normalizeHex,
  parseIssuesToCandidates,
  parseUsbIds,
  resolveCandidates,
  resolveCandidatesAsync
} from "./resolve_device.mjs";
import { parseLibratbagDeviceIni, searchOpenSourceEvidence } from "./oss_research.mjs";
import { extractProtocolWithAi, validateExtractedProfile } from "./ai_research.mjs";
import { buildPrBodyMarkdown, mergeProposalIntoDb } from "./pr_proposal_helper.mjs";
import telemetryWorker, { resetWorkerCachesForTest } from "../telemetry-worker/worker.js";

const sampleDb = {
  schemaVersion: 1,
  updatedAt: "2026-11-27T16:05:00Z",
  reportEndpointUrl: "https://battery-widget.ibrqhimklc.workers.dev",
  profiles: [
    {
      name: "Attack Shark R5 Ultra",
      category: "Mouse",
      vendorIdHex: "0x373E",
      productIdsHex: ["0x0047"]
    },
    {
      name: "Pulsar Wildcard",
      category: "Mouse",
      vendorIdHex: "0x3710",
      productIdsHex: []
    }
  ]
};

test("normalizeHex formats VID/PID consistently", () => {
  assert.equal(normalizeHex("0x373e"), "0x373E");
  assert.equal(normalizeHex("47"), "0x0047");
  assert.equal(normalizeHex(""), "0x0000");
});

test("inferCategory distinguishes Headset, Keyboard, Gamepad, and Mouse", () => {
  assert.equal(inferCategory("HyperX Cloud III Wireless"), "Headset");
  assert.equal(inferCategory("Keychron K2 Pro Keyboard"), "Keyboard");
  assert.equal(inferCategory("Sony DualSense Controller"), "Gamepad");
  assert.equal(inferCategory("ATK Blazing Sky F1 Mouse"), "Mouse");
});

test("isCoveredInDatabase checks exact PID and wildcard empty list", () => {
  assert.equal(isCoveredInDatabase(sampleDb, "0x373E", "0x0047"), true);
  assert.equal(isCoveredInDatabase(sampleDb, "0x373E", "0x0099"), false);
  assert.equal(isCoveredInDatabase(sampleDb, "0x3710", "0x1234"), true);
});

test("resolveCandidates resolves verified CompX OEM and keeps unknown vendors unresolved", () => {
  const result = resolveCandidates(
    sampleDb,
    [
      { vid: "0x373E", pid: "0x0047", productName: "Attack Shark R5 Ultra", maxIn: 64, maxOut: 64, maxFeat: 0 },
      { vid: "0x3554", pid: "0xFA12", productName: "ATK Blazing Sky F1", maxIn: 64, maxOut: 64, maxFeat: 0 },
      { vid: "0x9999", pid: "0x1234", productName: "Mystery Brand Device", maxIn: 64, maxOut: 64, maxFeat: 0 }
    ],
    {
      nowIso: "2026-11-27T20:00:00Z",
      usbIdsText: "9999  Mystery Corp\n\t1234  Secret Mouse\n"
    }
  );

  assert.equal(result.alreadyCovered.length, 1);
  assert.equal(result.resolved.length, 1);
  assert.equal(result.unresolved.length, 1);
  assert.equal(result.dbUpdated, true);
  assert.equal(result.resolved[0].family, "CompX/PAW3950");
  assert.equal(result.resolved[0].profile.checksumMode, "Compx55");
  assert.equal(result.db.updatedAt, "2026-11-27T20:00:00Z");

  assert.equal(result.unresolved[0].usbVendorName, "Mystery Corp");
  assert.equal(result.unresolved[0].usbDeviceName, "Secret Mouse");
});

test("matchKnownFamily skips CompX VID with too-short report descriptors", () => {
  const match = matchKnownFamily({
    vid: "0x3554",
    pid: "0xFA12",
    productName: "Boot Interface Only",
    maxIn: 8,
    maxOut: 8,
    maxFeat: 0
  });
  assert.equal(match, null);
});

test("parseUsbIds extracts vendor and device safely", () => {
  const text = [
    "# comment",
    "046d  Logitech, Inc.",
    "\tc547  Lightspeed Receiver",
    "1532  Razer USA, Ltd",
    "\t00aa  Viper V2 Pro"
  ].join("\n");

  assert.deepEqual(parseUsbIds(text, "0x046D", "0xC547"), {
    vendorName: "Logitech, Inc.",
    deviceName: "Lightspeed Receiver"
  });
  assert.deepEqual(parseUsbIds(text, "0x046D", "0x9999"), {
    vendorName: "Logitech, Inc.",
    deviceName: null
  });
});

test("isNonBatteryNoise filters virtual multitouch and ITE RGB devices", () => {
  assert.equal(isNonBatteryNoise({ vid: "0x00FF", pid: "0xBACC", productName: "Virtual Multitouch Device" }), true);
  assert.equal(isNonBatteryNoise({ vid: "0x048D", pid: "0x5702", productName: "ITE Device" }), true);
  assert.equal(isNonBatteryNoise({ vid: "0x04F3", pid: "0x026F", productName: "HighSpeed Receiver" }), false);
});

test("resolveCandidates ignores system noise and resolves Elan/PAW3950 passive-push family", () => {
  const result = resolveCandidates(sampleDb, [
    { vid: "0x00FF", pid: "0xBACC", productName: "Virtual Multitouch Device", maxIn: 65, maxOut: 65, maxFeat: 0 },
    { vid: "0x048D", pid: "0x5702", productName: "ITE Device", maxIn: 0, maxOut: 0, maxFeat: 64 },
    { vid: "0x04F3", pid: "0x026F", productName: "HighSpeed Receiver", maxIn: 0, maxOut: 0, maxFeat: 136 }
  ]);

  assert.equal(result.ignored.length, 2);
  assert.equal(result.unresolved.length, 0);
  assert.equal(result.resolved.length, 1);
  assert.equal(result.resolved[0].family, "Elan/PAW3950-Passive");
  assert.equal(result.resolved[0].profile.name, "Throne Repel 8K");
  assert.equal(result.resolved[0].profile.readPassiveInput, true);
  assert.equal(result.resolved[0].profile.expectedReportId, 4);
  assert.equal(result.resolved[0].profile.linkStatusByteIndex, 1);
  assert.deepEqual(result.resolved[0].profile.productIdsHex, ["0x026F", "0x026E"]);
});

test("isNonBatteryNoise filters HIDI2C touchpads and wired-only 0x30FA mice while keeping wireless", () => {
  assert.equal(isNonBatteryNoise({ vid: "0x093A", pid: "0x0255", productName: "HIDI2C Device" }), true);
  assert.equal(isNonBatteryNoise({ vid: "0x04F3", pid: "0x3158", productName: "HIDI2C Device" }), true);
  assert.equal(isNonBatteryNoise({ vid: "0x30FA", pid: "0x1440", productName: "USB GAMING MOUSE" }), true);
  assert.equal(isNonBatteryNoise({ vid: "0x30FA", pid: "0x1441", productName: "2.4G Wireless Gaming Mouse" }), false);
});

test("parseIssuesToCandidates extracts VID, PID, name, and report lengths from issue markdown", () => {
  const parsed = parseIssuesToCandidates([
    {
      number: 12,
      title: "[Unknown Device] MCHOSE K99 V3 (0x1234:0xABCD)",
      body: "## Anonim Cihaz Raporu\n\n- **Ürün Adı:** MCHOSE K99 V3\n- **VID:PID:** `0x1234:0xABCD`\n- **HID Rapor Boyutları:** `In:64 Out:32 Feat:8`"
    }
  ]);

  assert.equal(parsed.length, 1);
  assert.deepEqual(parsed[0], {
    vid: "0x1234",
    pid: "0xABCD",
    productName: "MCHOSE K99 V3",
    maxIn: 64,
    maxOut: 32,
    maxFeat: 8,
    issueNumber: 12
  });
});

test("parseLibratbagDeviceIni extracts matching USB device name and driver", () => {
  const ini = [
    "[Device]",
    "Name=Logitech G Pro X Superlight",
    "DeviceMatch=usb:046d:c547;usb:046d:4093",
    "Driver=hidpp20"
  ].join("\n");

  assert.deepEqual(parseLibratbagDeviceIni(ini, "0x046D", "0xC547"), {
    name: "Logitech G Pro X Superlight",
    driver: "hidpp20"
  });
  assert.equal(parseLibratbagDeviceIni(ini, "0x046D", "0x9999"), null);
});

test("searchOpenSourceEvidence gathers issue + comments and degrades gracefully on 403 code search", async () => {
  const calls = [];
  const mockFetch = async (url) => {
    calls.push(url);
    if (url.includes("/search/issues") && url.includes("1234%3Aabcd")) {
      return {
        ok: true,
        status: 200,
        json: async () => ({
          items: [
            {
              html_url: "https://github.com/example/repo/issues/42",
              repository_url: "https://api.github.com/repos/example/repo",
              title: "Support Foo Mouse 1234:abcd",
              body: "Needs report 0x05 query",
              comments: 1,
              comments_url: "https://api.github.com/repos/example/repo/issues/42/comments"
            }
          ]
        })
      };
    }
    if (url.includes("/issues/42/comments")) {
      return {
        ok: true,
        status: 200,
        json: async () => [{ body: "Battery is byte 4, charging byte 5" }]
      };
    }
    if (url.includes("/search/issues")) {
      return { ok: true, status: 200, json: async () => ({ items: [] }) };
    }
    if (url.includes("/search/code")) {
      return { ok: false, status: 403, json: async () => ({ message: "Forbidden" }) };
    }
    return { ok: false, status: 404, json: async () => ({}) };
  };

  const res = await searchOpenSourceEvidence(
    { vid: "0x1234", pid: "0xABCD" },
    { token: "ghp_test", fetchImpl: mockFetch }
  );

  assert.equal(res.evidence.length, 1);
  assert.equal(res.evidence[0].url, "https://github.com/example/repo/issues/42");
  assert.match(res.evidence[0].text, /Battery is byte 4/);
  assert.ok(res.searchErrors.includes("code_search:403"));
  assert.ok(calls.some((u) => u.includes("/search/code")));
});

test("validateExtractedProfile enforces strict schema and URL grounding", () => {
  const candidate = { vid: "0x1234", pid: "0xABCD" };
  const allowed = ["https://github.com/example/repo/issues/42"];

  // Valid passive profile
  const validPassive = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "Report 0x04 pushes battery at byte 4",
    sourceUrls: allowed,
    profile: {
      name: "Foo Wireless Mouse",
      category: "Mouse",
      vendorIdHex: "0x1234",
      productIdsHex: ["0xABCD"],
      readPassiveInput: true,
      expectedReportId: 4,
      batteryByteIndex: 4,
      chargingByteIndex: 5,
      chargingEqualsValue: 1,
      extraUnsafeField: "should_be_stripped"
    }
  }, candidate, allowed);

  assert.equal(validPassive.accepted, true);
  assert.equal(validPassive.profile.readPassiveInput, true);
  assert.equal("extraUnsafeField" in validPassive.profile, false);

  // Valid active query profile
  const validActive = validateExtractedProfile({
    status: "found",
    confidence: "medium",
    reason: "Query 08 03",
    sourceUrls: allowed,
    profile: {
      name: "Foo Query Mouse",
      category: "Mouse",
      vendorIdHex: "0x1234",
      productIdsHex: ["0xABCD"],
      queryPacketHex: "08 03",
      readPassiveInput: false,
      expectedReportId: 8,
      batteryByteIndex: 6,
      checksumMode: "Compx55",
      checksumByteIndex: 16
    }
  }, candidate, allowed);
  assert.equal(validActive.accepted, true);

  // Reject hallucinated URL
  const badUrl = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "test",
    sourceUrls: ["https://github.com/fake/hallucinated/issues/1"],
    profile: {
      name: "Foo",
      category: "Mouse",
      vendorIdHex: "0x1234",
      productIdsHex: ["0xABCD"],
      readPassiveInput: true,
      batteryByteIndex: 4
    }
  }, candidate, allowed);
  assert.equal(badUrl.accepted, false);
  assert.equal(badUrl.reason, "no_verified_source_urls");

  // Reject mismatched VID
  const badVid = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "test",
    sourceUrls: allowed,
    profile: {
      name: "Foo",
      category: "Mouse",
      vendorIdHex: "0x9999",
      productIdsHex: ["0xABCD"],
      readPassiveInput: true,
      batteryByteIndex: 4
    }
  }, candidate, allowed);
  assert.equal(badVid.accepted, false);

  // Reject invalid checksumMode & missing passive+query
  const badMode = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "test",
    sourceUrls: allowed,
    profile: {
      name: "Foo",
      category: "Mouse",
      vendorIdHex: "0x1234",
      productIdsHex: ["0xABCD"],
      readPassiveInput: false,
      queryPacketHex: "",
      batteryByteIndex: 4
    }
  }, candidate, allowed);
  assert.equal(badMode.accepted, false);

  const badChecksum = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "test",
    sourceUrls: allowed,
    profile: {
      name: "Foo",
      category: "Mouse",
      vendorIdHex: "0x1234",
      productIdsHex: ["0xABCD"],
      readPassiveInput: true,
      checksumMode: "BogusAlgo",
      batteryByteIndex: 4
    }
  }, candidate, allowed);
  assert.equal(badChecksum.accepted, false);

  // High confidence non_battery
  const nonBat = validateExtractedProfile({
    status: "non_battery",
    confidence: "high",
    reason: "Wired RGB hub only",
    sourceUrls: allowed
  }, candidate, allowed);
  assert.equal(nonBat.accepted, false);
  assert.equal(nonBat.isNonBattery, true);
});

test("extractProtocolWithAi falls back to gpt-4o-mini on 429 rate limit", async () => {
  const modelsTried = [];
  const mockFetch = async (_url, init) => {
    const body = JSON.parse(init.body);
    modelsTried.push(body.model);
    if (body.model === "openai/gpt-4o") {
      return { ok: false, status: 429, json: async () => ({}) };
    }
    return {
      ok: true,
      status: 200,
      json: async () => ({
        choices: [
          {
            message: {
              content: JSON.stringify({
                status: "found",
                confidence: "high",
                reason: "Passive report 0x05 byte 3",
                sourceUrls: ["https://github.com/example/repo/issues/9"],
                profile: {
                  name: "Fallback Wireless Mouse",
                  category: "Mouse",
                  vendorIdHex: "0x1111",
                  productIdsHex: ["0x2222"],
                  readPassiveInput: true,
                  expectedReportId: 5,
                  batteryByteIndex: 3
                }
              })
            }
          }
        ]
      })
    };
  };

  const res = await extractProtocolWithAi(
    { vid: "0x1111", pid: "0x2222", productName: "Fallback Wireless Mouse" },
    [{ source: "github-issue", title: "Mouse", url: "https://github.com/example/repo/issues/9", text: "report 5 byte 3" }],
    { token: "ghp_test", fetchImpl: mockFetch }
  );

  assert.deepEqual(modelsTried, ["openai/gpt-4o", "openai/gpt-4o-mini"]);
  assert.equal(res.accepted, true);
  assert.equal(res.model, "openai/gpt-4o-mini");
  assert.equal(res.profile.batteryByteIndex, 3);
});

test("resolveCandidatesAsync integrates Layer 1 noise, Layer 2 CompX, Layer 3+4 AI PR proposal, and unresolved", async () => {
  const mockFetch = async (url, init) => {
    if (url.includes("models.github.ai")) {
      const payload = JSON.parse(init.body);
      const userContent = payload.messages[1].content;
      if (userContent.includes("0x1111:0x2222")) {
        return {
          ok: true,
          status: 200,
          json: async () => ({
            choices: [
              {
                message: {
                  content: JSON.stringify({
                    status: "found",
                    confidence: "high",
                    reason: "Verified query 0xAA byte 2",
                    sourceUrls: ["https://github.com/oss/mouse/issues/1"],
                    profile: {
                      name: "OSS Discovered Mouse",
                      category: "Mouse",
                      vendorIdHex: "0x1111",
                      productIdsHex: ["0x2222"],
                      queryPacketHex: "AA 01",
                      readPassiveInput: false,
                      expectedReportId: 170,
                      batteryByteIndex: 2
                    }
                  })
                }
              }
            ]
          })
        };
      }
    }
    if (url.includes("/search/issues") && url.includes("1111")) {
      return {
        ok: true,
        status: 200,
        json: async () => ({
          items: [
            {
              html_url: "https://github.com/oss/mouse/issues/1",
              repository_url: "https://api.github.com/repos/oss/mouse",
              title: "Protocol 1111:2222",
              body: "Send AA 01, battery at byte 2",
              comments: 0
            }
          ]
        })
      };
    }
    return { ok: true, status: 200, json: async () => ({ items: [] }) };
  };

  const result = await resolveCandidatesAsync(
    sampleDb,
    [
      { vid: "0x093A", pid: "0x0255", productName: "HIDI2C Device", maxIn: 0, maxOut: 0, maxFeat: 64 },
      { vid: "0x3554", pid: "0xFA12", productName: "ATK Blazing Sky F1", maxIn: 64, maxOut: 64, maxFeat: 0 },
      { vid: "0x1111", pid: "0x2222", productName: "OSS Wireless Mouse", maxIn: 64, maxOut: 64, maxFeat: 0 },
      { vid: "0x8888", pid: "0x9999", productName: "Truly Unknown Mouse", maxIn: 64, maxOut: 64, maxFeat: 0 }
    ],
    {
      enableAi: true,
      githubToken: "ghp_mock",
      fetchImpl: mockFetch,
      nowIso: "2026-11-28T09:00:00Z"
    }
  );

  assert.equal(result.ignored.length, 1);
  assert.equal(result.resolved.length, 1);
  assert.equal(result.aiProposals.length, 1);
  assert.equal(result.unresolved.length, 1);
  assert.equal(result.dbUpdated, true);
  // Layer 4 AI proposal must NOT be written into main db directly
  assert.equal(result.db.profiles.some((p) => p.vendorIdHex === "0x1111"), false);
  assert.equal(result.aiProposals[0].profile.name, "OSS Discovered Mouse");
  assert.equal(result.aiProposals[0].updatedDb.profiles.some((p) => p.vendorIdHex === "0x1111"), true);
  assert.equal(result.unresolved[0].vid, "0x8888");
});

test("isNonBatteryNoise filters wired Razer DeathAdder Essential 0x1532:0x006E while keeping wireless Razer", () => {
  assert.equal(isNonBatteryNoise({ vid: "0x1532", pid: "0x006E", productName: "Razer DeathAdder Essential" }), true);
  assert.equal(isNonBatteryNoise({ vid: "0x1532", pid: "0x00B7", productName: "Razer DeathAdder V3 Pro" }), false);
});

test("pr_proposal_helper merges single AI profile cleanly and renders markdown PR body", () => {
  const sampleProposal = {
    vid: "0x1234",
    pid: "0x5678",
    model: "openai/gpt-4o",
    confidence: "high",
    reason: "Report 0x04 byte 6",
    issueNumber: 10,
    sourceUrls: ["https://github.com/example/repo/issues/1"],
    profile: {
      name: "Test Wireless Device",
      category: "Mouse",
      vendorIdHex: "0x1234",
      productIdsHex: ["0x5678"],
      readPassiveInput: true,
      expectedReportId: 4,
      batteryByteIndex: 6,
      maxBatteryValue: 100
    }
  };

  const merged = mergeProposalIntoDb(sampleDb, sampleProposal, "2026-12-01T16:00:00Z");
  assert.equal(merged.added, true);
  assert.equal(merged.db.updatedAt, "2026-12-01T16:00:00Z");
  assert.equal(merged.db.profiles.some((p) => p.vendorIdHex === "0x1234"), true);

  // Deduplicates on second merge
  const mergedAgain = mergeProposalIntoDb(merged.db, sampleProposal, "2026-12-01T16:05:00Z");
  assert.equal(mergedAgain.added, false);

  const md = buildPrBodyMarkdown(sampleProposal);
  assert.match(md, /Test Wireless Device/);
  assert.match(md, /`0x1234:0x5678`/);
  assert.match(md, /#10/);
  assert.match(md, /```json/);
});

test("self-healing-profiles.yml has valid run-block indentation and zero secrets in if conditions", () => {
  const thisDir = path.dirname(fileURLToPath(import.meta.url));
  const ymlPath = path.resolve(thisDir, "../../.github/workflows/self-healing-profiles.yml");
  const lines = fs.readFileSync(ymlPath, "utf8").split(/\r?\n/);

  let inRunBlock = false;
  let runIndent = 0;

  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (/^\s*if:.*secrets\./.test(line)) {
      assert.fail(`Forbidden secrets.* reference in if: expression at line ${i + 1}: ${line}`);
    }

    const indent = line.search(/\S/);
    if (indent === -1)
      continue;

    if (inRunBlock) {
      if (indent <= runIndent && /^\s*(-\s+name:|name:|uses:|if:|env:|shell:|with:|id:|jobs:|\w+:)/.test(line)) {
        inRunBlock = false;
      } else if (indent <= runIndent) {
        assert.fail(`Line ${i + 1} inside YAML run: | block has invalid column-0/shallow indentation (${indent} <= ${runIndent}): ${line}`);
      }
    }

    if (/^\s*run:\s*\|\s*$/.test(line)) {
      inRunBlock = true;
      runIndent = indent;
    }
  }
});

test("validateExtractedProfile supports Phase 2 declarative fields and rejects invalid values", () => {
  const candidate = { vid: "0x320F", pid: "0x5088" };
  const allowed = ["https://github.com/example/vgn/issues/10"];

  const valid = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "Report 0x04 FF1C:0092 with 2500ms timeout and two-step charging",
    sourceUrls: allowed,
    profile: {
      name: "VXE V87 Test",
      category: "Keyboard",
      vendorIdHex: "0x320F",
      productIdsHex: ["0x5088"],
      usagePageHex: "0xFF1C",
      usageHex: "0x0092",
      queryPacketHex: "04 00 00 1A 06",
      readTimeoutMs: 2500,
      rejectEcho: true,
      multiCollectionRead: true,
      sleepByteIndex: 3,
      sleepByteValue: 255,
      responseMatchBytes: { "3": "0x1A", "4": "06" },
      chargingQueryPacketHex: "04 00 00 1A 07",
      chargingResponseReportId: 4,
      chargingResponseMatchBytes: { "3": "0x1A", "4": "0x07" },
      chargingResponseByteIndex: 8,
      chargingTrueValues: [1, 2],
      expectedReportId: 4,
      batteryByteIndex: 8
    }
  }, candidate, allowed);

  assert.equal(valid.accepted, true);
  assert.equal(valid.profile.usageHex, "0x0092");
  assert.equal(valid.profile.readTimeoutMs, 2500);
  assert.equal(valid.profile.rejectEcho, true);
  assert.equal(valid.profile.multiCollectionRead, true);
  assert.deepEqual(valid.profile.responseMatchBytes, { "3": "0x1A", "4": "0x06" });
  assert.equal(valid.profile.chargingQueryPacketHex, "04 00 00 1A 07");
  assert.deepEqual(valid.profile.chargingTrueValues, [1, 2]);

  const badTimeout = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "test",
    sourceUrls: allowed,
    profile: {
      name: "Bad Timeout",
      category: "Keyboard",
      vendorIdHex: "0x320F",
      productIdsHex: ["0x5088"],
      readPassiveInput: true,
      readTimeoutMs: 99999,
      batteryByteIndex: 8
    }
  }, candidate, allowed);
  assert.equal(badTimeout.accepted, false);
  assert.equal(badTimeout.reason, "invalid_readTimeoutMs");

  const badMatch = validateExtractedProfile({
    status: "found",
    confidence: "high",
    reason: "test",
    sourceUrls: allowed,
    profile: {
      name: "Bad Match",
      category: "Keyboard",
      vendorIdHex: "0x320F",
      productIdsHex: ["0x5088"],
      readPassiveInput: true,
      responseMatchBytes: { "3": "NOT_HEX" },
      batteryByteIndex: 8
    }
  }, candidate, allowed);
  assert.equal(badMatch.accepted, false);
  assert.equal(badMatch.reason, "invalid_responseMatchBytes");
});

test("matchKnownFamily matches Elan passive and Evision/VGN keyboards from HID collections fingerprint", () => {
  const elanMatch = matchKnownFamily({
    vid: "0x04F3",
    pid: "0x0999",
    productName: "OEM Wireless Mouse",
    maxIn: 0,
    maxOut: 0,
    maxFeat: 64,
    collections: [
      { usagePage: "0x000A", usage: "0x0001", maxIn: 32, maxOut: 0, maxFeat: 0, inIds: [4], outIds: [], featIds: [] }
    ]
  });
  assert.ok(elanMatch);
  assert.equal(elanMatch.family, "Elan/PAW3950-Passive");
  assert.deepEqual(elanMatch.profile.productIdsHex, ["0x0999"]);

  const vgnMatch = matchKnownFamily({
    vid: "0x320F",
    pid: "0x5099",
    productName: "New VGN Wireless Receiver",
    maxIn: 64,
    maxOut: 64,
    maxFeat: 0,
    collections: [
      { usagePage: "0xFF1C", usage: "0x0092", maxIn: 64, maxOut: 64, maxFeat: 0, inIds: [4], outIds: [4], featIds: [] }
    ]
  });
  assert.ok(vgnMatch);
  assert.equal(vgnMatch.family, "Evision/VGN-Keyboard");
  assert.equal(vgnMatch.profile.usagePageHex, "0xFF1C");
  assert.equal(vgnMatch.profile.usageHex, "0x0092");
  assert.equal(vgnMatch.profile.readTimeoutMs, 2500);
  assert.equal(vgnMatch.profile.rejectEcho, true);
  assert.deepEqual(vgnMatch.profile.responseMatchBytes, { "3": "0x1A", "4": "0x06" });
});

test("extractProtocolWithAi includes HID collections fingerprint in AI prompt", async () => {
  let capturedPrompt = "";
  const mockFetch = async (_url, init) => {
    const body = JSON.parse(init.body);
    capturedPrompt = body.messages[1].content;
    return {
      ok: true,
      status: 200,
      json: async () => ({
        choices: [
          {
            message: {
              content: JSON.stringify({
                status: "insufficient_evidence",
                confidence: "low",
                reason: "Not enough bytes documented",
                sourceUrls: []
              })
            }
          }
        ]
      })
    };
  };

  await extractProtocolWithAi(
    {
      vid: "0xABCD",
      pid: "0xEF01",
      productName: "Mystery Wireless Mouse",
      maxIn: 64,
      maxOut: 64,
      maxFeat: 0,
      collections: [
        { usagePage: "0xFF02", usage: "0x0002", maxIn: 17, maxOut: 17, maxFeat: 0, inIds: [8], outIds: [8], featIds: [] }
      ]
    },
    [{ source: "github-issue", title: "Issue", url: "https://github.com/org/repo/issues/1", text: "raw capture" }],
    { token: "ghp_test", fetchImpl: mockFetch }
  );

  assert.match(capturedPrompt, /HID Collections Fingerprint:/);
  assert.match(capturedPrompt, /UsagePage=0xFF02 Usage=0x0002 In=17 Out=17 Feat=0 InIDs=\[8\] OutIDs=\[8\]/);
});

test("telemetry worker globally deduplicates known/closed/recent devices and never posts raw reports to Discord", async () => {
  const originalFetch = globalThis.fetch;
  const dispatchCalls = [];
  const discordCalls = [];
  resetWorkerCachesForTest();

  globalThis.fetch = async (url, init) => {
    const u = String(url);
    if (u.includes("raw.githubusercontent.com") && u.includes("profiles-db.json")) {
      return {
        ok: true,
        status: 200,
        json: async () => ({
          profiles: [
            { vendorIdHex: "0x373E", productIdsHex: ["0x0047"] },
            { vendorIdHex: "0x3710", productIdsHex: [] }
          ]
        })
      };
    }
    if (u.includes("api.github.com/repos/") && u.includes("/issues")) {
      return {
        ok: true,
        status: 200,
        json: async () => [
          { title: "[Unknown Device] Old Open Mouse (0xAAAA:0x1111)", state: "open" },
          { title: "[Unknown Device] Wired Rejected Mouse (0xBBBB:0x2222)", state: "closed" }
        ]
      };
    }
    if (u.includes("discord.com/api/webhooks")) {
      discordCalls.push({ url: u, body: JSON.parse(init.body) });
      return { ok: true, status: 200 };
    }
    if (u.includes("/dispatches")) {
      dispatchCalls.push({ url: u, body: JSON.parse(init.body) });
      return { ok: true, status: 204 };
    }
    return { ok: false, status: 404 };
  };

  try {
    const env = {
      DISCORD_WEBHOOK_URL: "https://discord.com/api/webhooks/test/secret",
      GITHUB_TOKEN: "ghp_dispatch",
      GITHUB_REPO: "ibrahimk63/battery-widget"
    };

    // 1. Legacy v1.3.2 payload for brand-new device (0x9999:0x1111)
    const legacyReq = new Request("https://worker.test/", {
      method: "POST",
      body: JSON.stringify({
        AppVersion: "1.3.2",
        DetectedDeviceCount: 1,
        UnknownHidCandidates: [
          { Vid: "0x9999", Pid: "0x1111", ProductName: "Legacy Mouse", MaxIn: 64, MaxOut: 64, MaxFeat: 0 }
        ]
      })
    });
    const legacyResp = await telemetryWorker.fetch(legacyReq, env);
    assert.equal(legacyResp.status, 200);
    const legacyJson = await legacyResp.json();
    assert.equal(legacyJson.githubDispatched, true);
    assert.equal(discordCalls.length, 0);
    assert.equal(dispatchCalls.length, 1);
    assert.equal(dispatchCalls[0].body.client_payload.candidates[0].collections, undefined);

    // 2. Repeating 0x9999:0x1111 immediately must be suppressed by in-isolate recentDispatched cache
    const repeatResp = await telemetryWorker.fetch(new Request("https://worker.test/", {
      method: "POST",
      body: JSON.stringify({
        AppVersion: "1.3.2",
        DetectedDeviceCount: 1,
        UnknownHidCandidates: [
          { Vid: "0x9999", Pid: "0x1111", ProductName: "Legacy Mouse", MaxIn: 64, MaxOut: 64, MaxFeat: 0 }
        ]
      })
    }), env);
    const repeatJson = await repeatResp.json();
    assert.equal(repeatJson.skipped, "all_known_or_already_tracked");
    assert.equal(dispatchCalls.length, 1);

    // 3. Mixed payload: noise + profiles-db exact + wildcard + open issue + closed issue + 1 brand-new v1.4.0 device
    const mixedReq = new Request("https://worker.test/", {
      method: "POST",
      body: JSON.stringify({
        AppVersion: "1.4.4",
        DetectedDeviceCount: 2,
        UnknownHidCandidates: [
          { Vid: "0x048D", Pid: "0x5702", ProductName: "ITE Device", MaxIn: 0, MaxOut: 0, MaxFeat: 64 },
          { Vid: "0x373E", Pid: "0x0047", ProductName: "Attack Shark R5 Ultra", MaxIn: 64, MaxOut: 64, MaxFeat: 0 },
          { Vid: "0x3710", Pid: "0x9988", ProductName: "Pulsar Wildcard", MaxIn: 64, MaxOut: 64, MaxFeat: 0 },
          { Vid: "0xAAAA", Pid: "0x1111", ProductName: "Old Open Mouse", MaxIn: 64, MaxOut: 64, MaxFeat: 0 },
          { Vid: "0xBBBB", Pid: "0x2222", ProductName: "Wired Rejected Mouse", MaxIn: 64, MaxOut: 64, MaxFeat: 0 },
          {
            Vid: "0x320F",
            Pid: "0x5099",
            ProductName: "VXE Receiver",
            MaxIn: 64,
            MaxOut: 64,
            MaxFeat: 0,
            Collections: [
              {
                UsagePageHex: "0xFF1C",
                UsageHex: "0x0092",
                MaxIn: 64,
                MaxOut: 64,
                MaxFeat: 0,
                InReportIds: [4],
                OutReportIds: [4],
                FeatReportIds: []
              }
            ]
          }
        ]
      })
    });
    const mixedResp = await telemetryWorker.fetch(mixedReq, env);
    assert.equal(mixedResp.status, 200);
    const mixedJson = await mixedResp.json();
    assert.equal(mixedJson.count, 1);
    assert.equal(discordCalls.length, 0);
    assert.equal(dispatchCalls.length, 2);
    assert.equal(dispatchCalls[1].body.client_payload.candidates.length, 1);
    assert.equal(dispatchCalls[1].body.client_payload.candidates[0].vid, "0x320F");
    assert.equal(dispatchCalls[1].body.client_payload.candidates[0].collections[0].usagePage, "0xFF1C");
    assert.deepEqual(dispatchCalls[1].body.client_payload.candidates[0].collections[0].outIds, [4]);
  } finally {
    resetWorkerCachesForTest();
    globalThis.fetch = originalFetch;
  }
});

test("self-healing-profiles.yml checks state: all for closed issues and sends Discord notification only for newly created issues", () => {
  const __dirname = path.dirname(fileURLToPath(import.meta.url));
  const ymlPath = path.resolve(__dirname, "../../.github/workflows/self-healing-profiles.yml");
  const yml = fs.readFileSync(ymlPath, "utf8");

  assert.match(yml, /state:\s*'all'/);
  assert.match(yml, /existing\.state === 'closed'/);
  assert.match(yml, /newlyCreatedIssues\.push\(/);
  assert.match(yml, /if \(newlyCreatedIssues\.length > 0 && discordUrl\)/);
});
