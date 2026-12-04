import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { setTimeout } from "node:timers/promises";
import { beforeEach, test } from "node:test";
import worker from "../worker.js";

const SITE = "https://siptool.clcohio.org";
const REPOSITORY = "https://github.com/clcdpc/sip-testing-tool";
const RELEASES = `${REPOSITORY}/releases`;
const LATEST_API = "https://api.github.com/repos/clcdpc/sip-testing-tool/releases/latest";
const PACKAGES = [
    ["/download/windows", "win-x64", "zip", "Windows", "x64 · ZIP"],
    ["/download/linux", "linux-x64", "AppImage", "Linux", "x64 · AppImage"],
    ["/download/mac-arm64", "osx-arm64", "zip", "macOS", "Apple Silicon · ZIP"],
    ["/download/mac-x64", "osx-x64", "zip", "macOS", "Intel · ZIP"],
];

function release(tag = "v3.0.2") {
    return {
        tag_name: tag,
        draft: false,
        prerelease: false,
        assets: PACKAGES.map(([, rid, extension]) => {
            const name = `SIP-Testing-Tool_${rid}_${tag}.${extension}`;
            return {
                name,
                state: "uploaded",
                browser_download_url: `${RELEASES}/download/${encodeURIComponent(tag)}/${encodeURIComponent(name)}`,
            };
        }),
    };
}

let now, entries, writes, requests, github, cache;

beforeEach(() => {
    now = 0;
    entries = new Map();
    writes = [];
    requests = [];
    github = async () => Response.json(release());
    cache = {
        async match(key) {
            const entry = entries.get(key);
            return entry && entry.expires > now ? entry.response.clone() : undefined;
        },
        async put(key, response) {
            const cacheControl = response.headers.get("Cache-Control");
            const seconds = Number(cacheControl?.split("=")[1]);
            writes.push({ key, cacheControl });
            entries.set(key, { response: response.clone(), expires: now + seconds });
        },
    };
    globalThis.caches = { open: async () => cache };
    globalThis.fetch = async (url, options) => {
        requests.push({ url, options });
        return github(url, options);
    };
});

async function request(path, method = "GET") {
    const pending = [];
    const response = await worker.fetch(new Request(new URL(path, SITE), { method }), {}, {
        waitUntil: promise => pending.push(promise),
    });
    await Promise.all(pending);
    return response;
}

function assertRedirect(response, location) {
    assert.equal(response.status, 302);
    assert.equal(response.headers.get("Location"), location);
    assert.equal(response.headers.get("Cache-Control"), "no-store");
    assert.equal(response.body, null);
}

test("renders the latest stable version and four permanent links on the landing page", async () => {
    const response = await request("/");
    assert.equal(response.status, 200);
    assert.equal(response.headers.get("Content-Type"), "text/html; charset=utf-8");
    assert.equal(response.headers.get("Cache-Control"), "no-store");
    assert.match(response.headers.get("Content-Security-Policy"), /default-src 'none'; style-src 'unsafe-inline'/);
    assert.equal(response.headers.get("X-Content-Type-Options"), "nosniff");
    assert.equal(response.headers.get("Referrer-Policy"), "no-referrer");
    const page = await response.text();
    assert.match(page, /<h1>SIP Testing Tool<\/h1>/);
    assert.match(page, /Central Library Consortium/);
    assert.match(page, /Latest stable release <strong>v3\.0\.2<\/strong>/);
    for (const [path, , , platform, detail] of PACKAGES) {
        assert.ok(page.includes(`href="${path}">\n                        <span><strong>${platform}</strong><span class="detail">${detail}</span>`));
    }
    assert.ok(page.includes(`href="${RELEASES}">GitHub release notes`));
    assert.ok(page.includes(`href="${REPOSITORY}">Source repository`));
    assert.doesNotMatch(page, /ClickOnce|setup\.exe|\.application\b|application files|<script|releases\/download\//i);
});

test("redirects landing page aliases to the canonical URL without fetching GitHub", async () => {
    for (const path of ["/download", "/download/", "/download/index.html?source=bookmark"]) {
        assertRedirect(await request(path), `${SITE}/`);
    }
    assert.equal(requests.length, 0);
});

test("keeps all links available when GitHub is unreachable", async () => {
    github = async () => { throw new TypeError("upstream connection failed"); };
    const response = await request("/");
    assert.equal(response.status, 200);
    const page = await response.text();
    for (const [path] of PACKAGES) assert.ok(page.includes(`href="${path}"`));
    assert.ok(page.includes(`href="${RELEASES}"`));
    assert.doesNotMatch(page, /Latest stable release|upstream connection failed/);
    assert.equal(writes.length, 0);
});

test("rejects unsafe release tags and never uses the upstream release page URL", async () => {
    github = async () => Response.json({ ...release(), html_url: "https://example.invalid/" });
    const page = await (await request("/")).text();
    assert.doesNotMatch(page, /example\.invalid/);
    assert.match(page, /Latest stable release/);

    entries.clear();
    writes.length = 0;
    const injection = '"><script>alert(1)</script>';
    github = async () => Response.json(release(injection));
    const fallback = await (await request("/")).text();
    assert.ok(!fallback.includes(injection));
    assert.doesNotMatch(fallback, /Latest stable release|<script>/);
    assert.equal(writes.length, 0);
});

test("redirects each platform to its exact asset and ignores incoming query strings", async () => {
    const metadata = release();
    for (const [index, [path]] of PACKAGES.entries()) {
        const response = await request(`${path}?redirect=https://example.invalid/&version=v9.0.0`);
        assertRedirect(response, metadata.assets[index].browser_download_url);
    }
    assert.equal(requests.length, 1);
});

test("discovers future stable tags, including build metadata, with versioned asset names", async () => {
    const metadata = release("v12.4.30+build.001");
    metadata.assets[1].browser_download_url = metadata.assets[1].browser_download_url.replace("v12.4.30%2B", "v12.4.30+");
    github = async () => Response.json(metadata);
    assert.match(await (await request("/")).text(), /v12\.4\.30\+build\.001/);
    for (const [index, [path]] of PACKAGES.entries()) {
        assertRedirect(await request(path), metadata.assets[index].browser_download_url);
    }
});

test("matches the repository's stable release version cases", async () => {
    const cases = JSON.parse(readFileSync(new URL("../../../tests/release-version-cases.json", import.meta.url), "utf8"));
    for (const { version, valid, prerelease } of cases) {
        entries.clear();
        const metadata = release(`v${version}`);
        github = async () => Response.json(metadata);
        const response = await request("/download/windows");
        assert.equal(response.status, valid && !prerelease ? 302 : 503, JSON.stringify(version));
    }
});

test("returns 503 for missing, duplicate, incompatible or incomplete assets while serving other platforms", async () => {
    const changes = [
        assets => assets.splice(1, 1),
        assets => assets.push({ ...assets[1] }),
        assets => { assets[1].name = assets[1].name.replace(".AppImage", ".appimage"); },
        assets => { assets[1].name = assets[1].name.replace("linux-x64", "linux-arm64"); },
        assets => { assets[1].name = assets[1].name.replace("v3.0.2", "v3.0.1"); },
        assets => { assets[1].state = "starter"; },
    ];
    for (const change of changes) {
        const metadata = release();
        change(metadata.assets);
        github = async () => Response.json(metadata);
        const response = await request("/download/linux");
        assert.equal(response.status, 503);
        assert.equal(response.headers.get("Location"), null);
        assert.equal(response.headers.get("Retry-After"), "60");
        assert.ok((await response.text()).includes(RELEASES));
        assertRedirect(await request("/download/windows"), metadata.assets[0].browser_download_url);
    }
    assert.equal(writes.length, 0);
});

test("rejects unexpected asset URLs, including other repositories, tags and filenames", async () => {
    const url = release().assets[0].browser_download_url;
    const invalid = [
        "not a URL",
        url.replace("https:", "http:"),
        url.replace("github.com", "github.com.example.invalid"),
        url.replace("github.com", "user@github.com"),
        url.replace("clcdpc", "another-owner"),
        url.replace("/v3.0.2/", "/v3.0.1/"),
        url.replace("win-x64", "osx-x64"),
        url.replace("/download/v", "/download%2Fv"),
        url.replace("/download/v", "/download/skip/../v"),
        `${url}?download=1`,
        `${url}#download`,
    ];
    for (const location of invalid) {
        const metadata = release();
        metadata.assets[0].browser_download_url = location;
        github = async () => Response.json(metadata);
        const response = await request("/download/windows");
        assert.equal(response.status, 503, location);
        assert.equal(response.headers.get("Location"), null);
    }
    assert.equal(writes.length, 0);
});

test("serves the latest-release shortcut directly, handles unknown paths and rejects unsupported methods", async () => {
    assertRedirect(await request("/download/latest?next=https://example.invalid"), `${RELEASES}/latest`);
    for (const path of ["/download/unknown", "/download/windows/", "/download/.release-metadata"]) {
        assert.equal((await request(path)).status, 404);
    }
    const response = await request("/download/windows", "POST");
    assert.equal(response.status, 405);
    assert.equal(response.headers.get("Allow"), "GET, HEAD");
    assert.equal(requests.length, 0);
});

test("HEAD preserves GET status and headers without a response body", async () => {
    for (const path of ["/", "/download/", "/download/latest", "/download/windows", "/download/unknown"]) {
        const get = await request(path);
        const head = await request(path, "HEAD");
        assert.equal(head.status, get.status);
        assert.deepEqual([...head.headers], [...get.headers]);
        assert.equal(head.body, null);
    }
    entries.clear();
    github = async () => new Response(null, { status: 503 });
    const error = await request("/download/linux", "HEAD");
    assert.equal(error.status, 503);
    assert.equal(error.headers.get("Retry-After"), "60");
    assert.equal(error.body, null);
});

test("fetches GitHub's latest endpoint and shares a ten-minute cache across the landing page and all downloads", async () => {
    await request("/");
    for (const [path] of PACKAGES) await request(path);
    assert.equal(requests.length, 1);
    const [{ url, options }] = requests;
    assert.equal(url, LATEST_API);
    const headers = new Headers(options.headers);
    assert.equal(headers.get("Accept"), "application/vnd.github+json");
    assert.equal(headers.get("User-Agent"), "sip-tool-downloads");
    assert.equal(headers.get("X-GitHub-Api-Version"), "2026-03-10");
    assert.equal(headers.has("Authorization"), false);
    assert.equal(options.redirect, "manual");
    assert.equal(writes.length, 1);
    assert.equal(writes[0].cacheControl, "max-age=600");
});

test("refreshes an expired or corrupt cache entry", async () => {
    await request("/download/windows");
    const { key } = writes[0];
    const next = release("v3.1.0");
    github = async () => Response.json(next);
    now = 599;
    assertRedirect(await request("/download/mac-arm64"), release().assets[2].browser_download_url);
    now = 600;
    assertRedirect(await request("/download/mac-arm64"), next.assets[2].browser_download_url);
    assert.equal(requests.length, 2);

    for (const response of [new Response("{"), Response.json({ tag_name: next.tag_name }), Response.json({ ...next, assets: [] })]) {
        entries.set(key, { response, expires: now + 600 });
        assertRedirect(await request("/download/linux"), next.assets[1].browser_download_url);
    }
    assert.equal(requests.length, 5);
    assert.ok(writes.every(write => write.key === key));
});

test("handles GitHub failures, rate limits, invalid JSON and invalid metadata without caching", async () => {
    const responses = [
        () => new Response(null, { status: 302, headers: { Location: "https://example.invalid/" } }),
        () => new Response("private upstream details", { status: 500 }),
        () => new Response(null, { status: 403 }),
        () => new Response(null, { status: 429 }),
        () => new Response("{"),
        () => Response.json(null),
        () => Response.json({ ...release(), draft: true }),
        () => Response.json({ ...release(), prerelease: true }),
        () => Response.json({ ...release(), draft: undefined }),
        () => Response.json({ ...release(), tag_name: "v3.0.2\n" }),
        () => Response.json({ ...release(), assets: {} }),
        () => Response.json({ ...release(), assets: [{ name: "incomplete" }] }),
    ];
    for (const response of responses) {
        github = async () => response();
        const error = await request("/download/windows");
        assert.equal(error.status, 503);
        assert.equal(error.headers.get("Retry-After"), "60");
        assert.doesNotMatch(await error.text(), /private upstream details/);
    }
    assert.equal(writes.length, 0);
    assert.equal(requests.length, responses.length);
});

test("bounds upstream requests with an abort signal and returns a controlled timeout", async context => {
    const timeout = AbortSignal.timeout;
    let requestedDelay;
    context.mock.method(AbortSignal, "timeout", milliseconds => {
        requestedDelay = milliseconds;
        return timeout(5);
    });
    github = async (_url, { signal }) => {
        await setTimeout(1000, undefined, { signal });
        return Response.json(release());
    };
    assert.equal((await request("/download/windows")).status, 503);
    assert.equal(requestedDelay, 3000);
    assert.equal(requests[0].options.signal.aborted, true);
    assert.equal(writes.length, 0);
});

test("falls back to GitHub when the cache cannot open, read or write", async () => {
    const unavailable = async () => { throw new Error("cache unavailable"); };
    const location = release().assets[0].browser_download_url;
    globalThis.caches.open = unavailable;
    assertRedirect(await request("/download/windows"), location);

    globalThis.caches.open = async () => cache;
    cache.match = unavailable;
    assertRedirect(await request("/download/windows"), location);
    assert.equal(writes.length, 1);

    cache.put = unavailable;
    assertRedirect(await request("/download/windows"), location);
    assert.equal(requests.length, 3);
});

test("configures only the intended routes and keeps ClickOnce requests on the origin", () => {
    const config = readFileSync(new URL("../wrangler.toml", import.meta.url), "utf8");
    const routes = [...config.matchAll(/^pattern = "([^"]+)"$/gm)].map(([, pattern]) => pattern);
    assert.deepEqual(routes, ["siptool.clcohio.org/", "siptool.clcohio.org/download", "siptool.clcohio.org/download/*"]);
    assert.equal([...config.matchAll(/^zone_name = "clcohio\.org"$/gm)].length, routes.length);
    assert.doesNotMatch(config, /^route\s*=|custom_domain\s*=\s*true/m);
    assert.match(config, /^workers_dev = false$/m);
    assert.match(config, /^preview_urls = false$/m);

    const isRouted = path => routes.some(pattern => {
        const target = `siptool.clcohio.org${path}`;
        return pattern.endsWith("*") ? target.startsWith(pattern.slice(0, -1)) : target === pattern;
    });
    for (const path of ["/", "/download", "/download/", "/download/index.html", "/download/windows?x=1"]) {
        assert.ok(isRouted(path), path);
    }
    for (const path of ["/?x=1", "/download?x=1", "/setup.exe", "/sip-testing-tool.application?x=1", "/Application%20Files/sip-testing-tool_3_0_2_0/sip-testing-tool.exe.deploy"]) {
        assert.ok(!isRouted(path), path);
    }
});
