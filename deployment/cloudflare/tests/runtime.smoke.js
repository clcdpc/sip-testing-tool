import assert from "node:assert/strict";
import { test } from "node:test";

const origin = "http://127.0.0.1:8787";
const request = (path, method = "GET") => fetch(`${origin}${path}`, {
    method,
    redirect: "manual",
    signal: AbortSignal.timeout(3000),
});

test("local Workers runtime handles redirects, HEAD and an unknown path", async () => {
    const alias = await request("/download/index.html");
    assert.equal(alias.status, 302);
    // Wrangler's local proxy can rewrite redirects to the configured hostname.
    assert.equal(new URL(alias.headers.get("Location"), origin).pathname, "/");

    const latest = await request("/download/latest?source=smoke-test", "HEAD");
    assert.equal(latest.status, 302);
    assert.equal(latest.headers.get("Location"), "https://github.com/clcdpc/sip-testing-tool/releases/latest");
    assert.equal(latest.headers.get("Cache-Control"), "no-store");
    assert.equal(latest.body, null);

    const retired = await request("/download/mock-server/osx-x64", "HEAD");
    assert.equal(retired.status, 410);
    assert.equal(retired.headers.get("Location"), null);
    assert.equal(retired.body, null);

    assert.equal((await request("/download/unknown")).status, 404);
});

test("local Workers runtime handles an unconfigured GitHub secret", async () => {
    for (const path of ["/download/windows", "/download/windows-arm64", "/download/linux-arm64", "/download/console/win-x64", "/download/mock-server/linux-arm64"]) {
        const platform = await request(path, "HEAD");
        assert.equal(platform.status, 503);
        assert.equal(platform.headers.get("Retry-After"), "60");
        assert.equal(platform.headers.get("Location"), null);
    }

    const landing = await request("/");
    assert.equal(landing.status, 200);
    const page = await landing.text();
    assert.match(page, /GitHub release notes/);
    assert.match(page, /Source repository/);
    assert.match(page, /SIP Console usage guide/);
    assert.match(page, /SIP Mock Server usage guide/);
    assert.doesNotMatch(page, /Latest stable release|\/download\/(?:windows|linux)-arm64/);
    assert.doesNotMatch(page, /href="\/download\/(?:console|mock-server)\//);
});
