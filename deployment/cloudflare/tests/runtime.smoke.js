import assert from "node:assert/strict";
import { test } from "node:test";

test("local Workers runtime handles redirects, HEAD and an unknown path", async () => {
    const origin = "http://127.0.0.1:8787";
    const request = (path, method = "GET") => fetch(`${origin}${path}`, {
        method,
        redirect: "manual",
        signal: AbortSignal.timeout(3000),
    });

    const alias = await request("/download/index.html");
    assert.equal(alias.status, 302);
    // Wrangler's local proxy can rewrite redirects to the configured hostname.
    assert.equal(new URL(alias.headers.get("Location"), origin).pathname, "/");

    const latest = await request("/download/latest?source=smoke-test", "HEAD");
    assert.equal(latest.status, 302);
    assert.equal(latest.headers.get("Location"), "https://github.com/clcdpc/sip-testing-tool/releases/latest");
    assert.equal(latest.headers.get("Cache-Control"), "no-store");
    assert.equal(latest.body, null);

    assert.equal((await request("/download/unknown")).status, 404);
});
