import test from "node:test";
import assert from "node:assert/strict";
import { installFetchDiagnostics, providerFailureDetails } from "../OwlAgents.Core/Services/Pi/owl-pi-runtime-guard.ts";

test("fetch diagnostics preserve cause codes, redact secrets and rethrow the same error", async () => {
  const original = globalThis.fetch;
  const fixtureKey = ["sk", "fake"].join("-");
  const cause = Object.assign(new Error(`socket reset https://user:password@example.test/x?token=secret Bearer secret ${fixtureKey}`), { code: "ECONNRESET" });
  const error = new TypeError("fetch failed", { cause });
  const lines = [];
  globalThis.fetch = async () => { throw error; };
  try {
    installFetchDiagnostics(line => lines.push(line));
    const wrapped = globalThis.fetch;
    installFetchDiagnostics(line => lines.push(line));
    assert.equal(globalThis.fetch, wrapped);
    await assert.rejects(() => fetch("https://example.test/request?api_key=private", { headers: { Authorization: "Bearer private" } }), e => e === error);
    assert.equal(lines.length, 1);
    assert.match(lines[0], /ECONNRESET/);
    assert.match(lines[0], /fetch failed/);
    assert.doesNotMatch(lines[0], /secret|password|private/);
    assert.ok(!lines[0].includes(fixtureKey));
    assert.equal(JSON.parse(lines[0].slice("OWL_PI_PROVIDER_ERROR ".length)).host, "example.test");
  } finally { globalThis.fetch = original; }
});

test("aggregate and cyclic causes are bounded and a logging failure cannot replace fetch failure", async () => {
  const cause = Object.assign(new Error("connection refused"), { code: "ECONNREFUSED" });
  cause.cause = cause;
  const error = new AggregateError([cause], "fetch failed", { cause });
  assert.equal(providerFailureDetails(error).length, 2);
  const original = globalThis.fetch;
  globalThis.fetch = async () => { throw error; };
  try {
    installFetchDiagnostics(() => { throw new Error("log failed"); });
    await assert.rejects(() => fetch("https://example.test"), e => e === error);
  } finally { globalThis.fetch = original; }
});
