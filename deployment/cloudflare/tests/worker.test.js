import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { setImmediate, setTimeout } from "node:timers/promises";
import { beforeEach, test } from "node:test";
import worker, { ReleaseCooldown } from "../worker.js";

const SITE = "https://siptool.clcohio.org";
const METADATA_KEY = `${SITE}/download/.release-metadata`;
const REPOSITORY = "https://github.com/clcdpc/sip-testing-tool";
const RELEASES = `${REPOSITORY}/releases`;
const LATEST_API = "https://api.github.com/repos/clcdpc/sip-testing-tool/releases/latest";
const TEST_TOKEN = "fake-worker-test-token";
const chromeAgent = platform => `Mozilla/5.0 (${platform}) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36`;
const WINDOWS_AGENT = chromeAgent("Windows NT 10.0; Win64; x64");
const CHROMIUM_LINUX_AGENT = chromeAgent("X11; Linux x86_64");
const FIREFOX_WINDOWS_AGENT = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:145.0) Gecko/20100101 Firefox/145.0";
const FIREFOX_LINUX_AGENT = "Mozilla/5.0 (X11; Linux x86_64; rv:145.0) Gecko/20100101 Firefox/145.0";
const FIREFOX_WINDOWS_ARM64_AGENT = FIREFOX_WINDOWS_AGENT.replace("Win64; x64", "ARM64");
const FIREFOX_LINUX_ARM64_AGENT = FIREFOX_LINUX_AGENT.replace("x86_64", "aarch64");
const MAC_AGENT = chromeAgent("Macintosh; Intel Mac OS X 10_15_7");
const X64_HINTS = { "Sec-CH-UA-Arch": '"x86"', "Sec-CH-UA-Bitness": '"64"' };
const ARM64_HINTS = { ...X64_HINTS, "Sec-CH-UA-Arch": '"arm"' };
const PACKAGES = [
    ["/download/windows", "win-x64", "zip", "Windows", "x64 · ZIP"],
    ["/download/linux", "linux-x64", "AppImage", "Linux", "x64 · AppImage"],
];
const ARM64_PACKAGES = [
    ["/download/windows-arm64", "win-arm64", "zip", "Windows", "ARM64 · ZIP"],
    ["/download/linux-arm64", "linux-arm64", "AppImage", "Linux", "ARM64 · AppImage"],
];
const ALL_PACKAGES = [PACKAGES[0], ARM64_PACKAGES[0], PACKAGES[1], ARM64_PACKAGES[1]];
const COMMAND_LINE_PACKAGES = [["console", "SIP-Console"], ["mock-server", "SIP-Mock-Server"]].flatMap(([product, prefix]) =>
    ALL_PACKAGES.map(([, rid, , platform]) => [`/download/${product}/${rid}`, rid, platform === "Windows" ? "zip" : "tar.gz", platform, null, prefix]));

function release(tag = "v3.0.2", packages = PACKAGES) {
    return {
        tag_name: tag,
        draft: false,
        prerelease: false,
        assets: packages.map(([, rid, extension, , , prefix = "SIP-Testing-Tool"]) => {
            const name = `${prefix}_${rid}_${tag}.${extension}`;
            return {
                name,
                state: "uploaded",
                browser_download_url: `${RELEASES}/download/${encodeURIComponent(tag)}/${encodeURIComponent(name)}`,
            };
        }),
    };
}

let now, entries, writes, requests, github, cache, cooldown, env;

beforeEach(context => {
    now = Date.UTC(2026, 11, 4, 12);
    context.mock.method(Date, "now", () => now);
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
            entries.set(key, { response: response.clone(), expires: now + seconds * 1000 });
        },
    };
    globalThis.caches = { open: async () => cache };
    const objects = new Map();
    env = {
        GITHUB_TOKEN: TEST_TOKEN,
        RELEASE_COOLDOWN: {
            getByName(colo) {
                if (!objects.has(colo)) {
                    const storage = new Map();
                    const kv = {
                        get: key => storage.get(key),
                        put: (key, value) => storage.set(key, value),
                    };
                    const object = new ReleaseCooldown({ storage: { kv } });
                    objects.set(colo, { storage, fetch: (url, options) => object.fetch(new Request(url, options)) });
                }
                return objects.get(colo);
            },
        },
    };
    cooldown = env.RELEASE_COOLDOWN.getByName("authenticated:ORD");
    globalThis.fetch = async (url, options) => {
        requests.push({ url, options });
        return github(url, options);
    };
});

function incomingRequest(path, method = "GET", colo = "ORD", headers) {
    const incoming = new Request(new URL(path, SITE), { method, headers });
    incoming.cf = { colo };
    return incoming;
}

async function request(path, method, colo, headers) {
    const pending = [];
    const response = await worker.fetch(incomingRequest(path, method, colo, headers), env, {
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

function assertUnavailable(response, retryAfter, message) {
    assert.equal(response.status, 503, message);
    assert.equal(response.headers.get("Retry-After"), String(retryAfter), message);
    assert.equal(response.headers.get("Cache-Control"), "no-store", message);
    assert.equal(response.headers.get("Location"), null, message);
}

function assertDownloadCards(page, message, packages = PACKAGES) {
    const paths = [...page.matchAll(/<a class="download" href="([^"]+)">/g)].map(([, path]) => path);
    assert.deepEqual(paths, packages.map(([path]) => path), message);
}

function recommendationLinks(page) {
    const links = /class="recommended-download" href="([^"]+)">\s*<strong>([^<]+)<\/strong>\s*<span class="detail">([^<]+)<\/span>/g;
    return [...page.matchAll(links)].map(match => match.slice(1));
}

test("serves desktop-only releases from the shared cache and shows both CLI products as unavailable", async () => {
    const historical = release("v3.0.3", [
        ...ALL_PACKAGES,
        ["/download/mac-arm64", "osx-arm64", "zip"],
        ["/download/mac-x64", "osx-x64", "zip"],
    ]);
    github = async () => Response.json(historical);
    const page = await (await request("/")).text();
    assertDownloadCards(page, "historical desktop cards", ALL_PACKAGES);
    assert.doesNotMatch(page, /href="\/download\/(?:mac-|(?:console|mock-server)\/osx-)/);
    assert.match(page, /<h2 id="console">SIP Console<\/h2>/);
    assert.match(page, /<h2 id="mock-server">SIP Mock Server<\/h2>/);
    assert.equal([...page.matchAll(/Stable downloads are currently unavailable\./g)].length, 2);
    for (const [path] of COMMAND_LINE_PACKAGES) {
        assert.ok(!page.includes(`href="${path}"`));
        assertUnavailable(await request(path, "HEAD"), 60);
    }
    for (const [index, [path]] of ALL_PACKAGES.entries()) {
        assertRedirect(await request(path), historical.assets[index].browser_download_url);
    }
    assert.equal(requests.length, 1);
});

test("serves all 12 application packages from one validated stable release", async () => {
    const packages = [...ALL_PACKAGES, ...COMMAND_LINE_PACKAGES];
    const combined = release("v3.1.0+build.7", packages);
    assert.equal(combined.assets.length, 12);
    github = async () => Response.json(combined);
    const page = await (await request("/", "GET", "ORD", { "User-Agent": WINDOWS_AGENT })).text();
    assertDownloadCards(page, "combined desktop cards", ALL_PACKAGES);
    assert.deepEqual(recommendationLinks(page).map(([path]) => path), ["/download/windows", "/download/windows-arm64"]);
    assert.ok(!page.includes("unavailable"));
    for (const [index, [path]] of packages.entries()) {
        assert.ok(page.includes(`href="${path}"`), path);
        assertRedirect(await request(`${path}?campaign=test`, "HEAD"), combined.assets[index].browser_download_url);
    }
    assert.equal((await request("/download/console/windows")).status, 404);
    assert.equal(requests.length, 1);
});

test("rejects missing, duplicate, mislabeled and malformed CLI assets without replacing them", async () => {
    const combined = release("v3.1.0", [...ALL_PACKAGES, ...COMMAND_LINE_PACKAGES]);
    const index = name => combined.assets.findIndex(asset => asset.name === name);
    combined.assets.splice(index("SIP-Console_win-arm64_v3.1.0.zip"), 1);
    const duplicate = combined.assets[index("SIP-Mock-Server_linux-arm64_v3.1.0.tar.gz")];
    combined.assets.push(duplicate, null);
    const wrongProduct = combined.assets[index("SIP-Console_win-x64_v3.1.0.zip")];
    wrongProduct.browser_download_url = wrongProduct.browser_download_url.replace("SIP-Console", "SIP-Mock-Server");
    const wrongFormat = combined.assets[index("SIP-Mock-Server_linux-x64_v3.1.0.tar.gz")];
    wrongFormat.name = wrongFormat.name.replace("tar.gz", "zip");
    github = async () => Response.json(combined);
    const page = await (await request("/")).text();
    assert.match(page, /Some platforms are unavailable/);
    for (const path of ["/download/console/win-arm64", "/download/console/win-x64", "/download/mock-server/linux-arm64", "/download/mock-server/linux-x64"]) {
        assert.ok(!page.includes(`href="${path}"`), path);
        assertUnavailable(await request(path), 60, path);
    }
    assertRedirect(await request("/download/windows"), combined.assets[0].browser_download_url);
    const availableAsset = combined.assets[index("SIP-Mock-Server_win-x64_v3.1.0.zip")];
    assertRedirect(await request("/download/mock-server/win-x64"), availableAsset.browser_download_url);
    assert.equal(requests.length, 1);
});

test("retires every macOS URL without reading GitHub release metadata", async () => {
    for (const path of [
        "/download/mac-arm64", "/download/mac-x64",
        "/download/console/osx-arm64", "/download/console/osx-x64",
        "/download/mock-server/osx-arm64", "/download/mock-server/osx-x64",
    ]) {
        for (const method of ["GET", "HEAD"]) {
            const response = await request(path + "?source=bookmark", method);
            assert.equal(response.status, 410, path);
            assert.equal(response.headers.get("Location"), null, path);
            assert.equal(response.headers.get("Cache-Control"), "no-store", path);
            if (method === "HEAD") {
                assert.equal(response.body, null, path);
            } else {
                const body = await response.text();
                assert.match(body, /Official macOS distributions have been discontinued\./);
                assert.ok(body.includes('href="' + RELEASES + '">GitHub Releases'));
            }
        }
    }
    assert.equal(requests.length, 0);
});

test("never serves a prerelease through a permanent CLI download path", async () => {
    const candidate = release("v3.1.0-beta.1", [...ALL_PACKAGES, ...COMMAND_LINE_PACKAGES]);
    candidate.prerelease = true;
    github = async () => Response.json(candidate);
    assertUnavailable(await request("/download/console/linux-x64"), 60);
    assertUnavailable(await request("/download/mock-server/win-x64"), 60);
    assert.equal(writes.length, 0);
});

test("renders the stable version and the two x64 desktop links for an older release", async () => {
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
    assertDownloadCards(page);
    for (const [path] of ARM64_PACKAGES) {
        const unavailable = await request(path);
        assert.equal(unavailable.status, 503);
        assert.equal(unavailable.headers.get("Location"), null);
    }
    assert.equal(requests.length, 1);
});

test("requests missing architecture hints and shows both desktop options without a processor family", async () => {
    github = async () => Response.json(release("v3.0.3", ALL_PACKAGES));
    const cases = [
        ["missing hints", {}, true],
        ["bitness only", { "Sec-CH-UA-Bitness": '"64"' }, true],
        ["empty hints", { "Sec-CH-UA-Arch": '""', "Sec-CH-UA-Bitness": '""' }, false],
        ["empty architecture", { ...X64_HINTS, "Sec-CH-UA-Arch": "" }, false],
    ];
    const architectureHeaders = "Sec-CH-UA-Arch, Sec-CH-UA-Bitness";
    const options = {
        Windows: [["/download/windows", "x64", "ZIP"], ["/download/windows-arm64", "ARM64", "ZIP"]],
        Linux: [["/download/linux", "x64", "AppImage"], ["/download/linux-arm64", "ARM64", "AppImage"]],
    };
    const browsers = [
        ["Chromium", "Windows", { "User-Agent": WINDOWS_AGENT, "Sec-CH-UA-Platform": '"Windows"' }],
        ["Chromium", "Linux", { "User-Agent": CHROMIUM_LINUX_AGENT, "Sec-CH-UA-Platform": '"Linux"' }],
        ["Firefox", "Windows", { "User-Agent": FIREFOX_WINDOWS_AGENT }],
        ["Firefox", "Linux", { "User-Agent": FIREFOX_LINUX_AGENT }],
    ];
    for (const [browser, platform, headers] of browsers) {
        for (const [name, hints, missing] of cases) {
            const label = `${browser} on ${platform} with ${name}`;
            const response = await request("/", "GET", "ORD", { ...headers, ...hints });
            assert.equal(response.status, 200, label);
            assert.equal(response.headers.get("Accept-CH"), architectureHeaders, label);
            assert.equal(response.headers.get("Critical-CH"), missing ? architectureHeaders : null, label);
            assert.equal(response.headers.get("Vary"),
                `User-Agent, Sec-CH-UA-Platform, Sec-CH-UA-Mobile, ${architectureHeaders}`, label);
            assert.equal(response.headers.get("Cache-Control"), "no-store", label);
            const page = await response.text();
            assert.deepEqual(recommendationLinks(page), options[platform], label);
            assert.ok(page.includes(`<h2 id="recommended">Download for ${platform}</h2>`), label);
            assert.match(page, /Choose the package that matches your system architecture\./, label);
            assert.match(page, /<h2 id="downloads">All downloads<\/h2>/, label);
            assertDownloadCards(page, label, ALL_PACKAGES);
        }
    }
});

test("labels unconfirmed options from processor family hints or ARM64 user-agent markers", async () => {
    const cases = [
        ["Linux ARM", CHROMIUM_LINUX_AGENT, { "Sec-CH-UA-Arch": '"arm"' }, ["/download/linux-arm64", "ARM64", "AppImage"]],
        ["Windows ARM", WINDOWS_AGENT, { ...ARM64_HINTS, "Sec-CH-UA-Bitness": '""' }, ["/download/windows-arm64", "ARM64", "ZIP"]],
        ["Windows x86", WINDOWS_AGENT, { "Sec-CH-UA-Arch": '"x86"' }, ["/download/windows", "x64", "ZIP"]],
        ["Linux x86", CHROMIUM_LINUX_AGENT, { ...X64_HINTS, "Sec-CH-UA-Bitness": "" }, ["/download/linux", "x64", "AppImage"]],
        ["Windows ARM64 user agent", FIREFOX_WINDOWS_ARM64_AGENT, {}, ["/download/windows-arm64", "ARM64", "ZIP"]],
        ["Linux aarch64 user agent", FIREFOX_LINUX_ARM64_AGENT, {}, ["/download/linux-arm64", "ARM64", "AppImage"]],
        ["Windows ARM64 user agent with bitness", FIREFOX_WINDOWS_ARM64_AGENT, { "Sec-CH-UA-Bitness": '"64"' }, ["/download/windows-arm64", "ARM64", "ZIP"]],
        ["Linux aarch64 user agent with empty family", FIREFOX_LINUX_ARM64_AGENT, { ...ARM64_HINTS, "Sec-CH-UA-Arch": '""' }, ["/download/linux-arm64", "ARM64", "AppImage"]],
    ];
    for (const packages of [PACKAGES, ALL_PACKAGES]) {
        entries.clear();
        const metadata = release("v3.0.3", packages);
        github = async () => Response.json(metadata);
        for (const [name, agent, hints, option] of cases) {
            const label = `${name} with ${packages.length} packages`;
            const response = await request("/", "GET", "ORD", { "User-Agent": agent, ...hints });
            assert.equal(response.headers.has("Critical-CH"), !("Sec-CH-UA-Arch" in hints && "Sec-CH-UA-Bitness" in hints), label);
            const page = await response.text();
            const index = packages.findIndex(([path]) => path === option[0]);
            const expected = index >= 0 ? [option] : [];
            assert.deepEqual(recommendationLinks(page), expected, label);
            assert.equal(page.includes('aria-labelledby="recommended"'), expected.length > 0, label);
            assert.ok(page.includes(`<h2 id="downloads">${expected.length ? "All downloads" : "Downloads"}</h2>`), label);
            assertDownloadCards(page, label, packages);
            if (index >= 0) assertRedirect(await request(option[0]), metadata.assets[index].browser_download_url);
        }
    }
});

test("recommends the matching desktop packages and keeps all download cards", async () => {
    const windowsOptions = [["/download/windows", "Download for Windows", "x64 · ZIP"]];
    const linuxOptions = [["/download/linux", "Download for Linux", "x64 · AppImage"]];
    const cases = [
        ["Windows", WINDOWS_AGENT, X64_HINTS, windowsOptions],
        ["Linux", CHROMIUM_LINUX_AGENT, X64_HINTS, linuxOptions],
    ];
    for (const [platform, agent, hints, expected] of cases) {
        const response = await request("/", "GET", "ORD", { "User-Agent": agent, ...hints });
        assert.equal(response.status, 200);
        assert.equal(response.headers.get("Cache-Control"), "no-store");
        assert.equal(response.headers.get("Critical-CH"), null);
        const page = await response.text();
        const section = /<section aria-labelledby="recommended">([\s\S]*?)<\/section>/.exec(page)?.[1];
        assert.ok(section?.includes(`<h2 id="recommended">Download for ${platform}</h2>`));
        assert.match(section, /Latest stable release <strong>v3\.0\.2<\/strong>/);
        assert.deepEqual(recommendationLinks(section), expected);
        assert.match(page, /<\/header>\s*<section aria-labelledby="recommended">[\s\S]*<h2 id="downloads">All downloads<\/h2>/);
        assertDownloadCards(page);
    }
    assert.equal(requests.length, 1);
    assert.deepEqual(writes, [{ key: METADATA_KEY, cacheControl: "max-age=600" }]);
});

test("omits the recommendation for unsupported platforms and architectures or an unknown user agent", async () => {
    github = async () => Response.json(release("v3.0.3", ALL_PACKAGES));
    const cases = [
        ["Android tablet", chromeAgent("Linux; Android 10; K")],
        ["iOS", "Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) AppleWebKit/605.1.15 Version/18.6 Mobile/15E148 Safari/604.1"],
        ["identifiable iPadOS", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15) AppleWebKit/605.1.15 Version/18.6 Mobile/15E148 Safari/604.1"],
        ["ChromeOS", chromeAgent("X11; CrOS x86_64 14541.0.0")],
        ["ChromeOS platform hint", CHROMIUM_LINUX_AGENT, { ...X64_HINTS, "Sec-CH-UA-Platform": '"Chrome OS"' }],
        ["conflicting desktop platform hint", WINDOWS_AGENT, { "Sec-CH-UA-Platform": '"Linux"' }],
        ["macOS", MAC_AGENT],
        ["macOS with architecture hints", MAC_AGENT, { ...ARM64_HINTS, "Sec-CH-UA-Platform": '"macOS"' }],
        ["FreeBSD", chromeAgent("X11; FreeBSD amd64"), X64_HINTS],
        ["mobile hint", MAC_AGENT, { "Sec-CH-UA-Mobile": "?1" }],
        ["Windows ARM64 with contradictory hints", FIREFOX_WINDOWS_ARM64_AGENT, X64_HINTS],
        ["Linux ARM64 with contradictory hints", FIREFOX_LINUX_ARM64_AGENT, X64_HINTS],
        ["Linux ARM64 with a contradictory family hint", CHROMIUM_LINUX_AGENT.replace("x86_64", "aarch64"), { "Sec-CH-UA-Arch": '"x86"' }],
        ["Windows ARM64 user agent with contradictory bitness", FIREFOX_WINDOWS_ARM64_AGENT, { "Sec-CH-UA-Bitness": '"32"' }],
        ["Linux ARM32", CHROMIUM_LINUX_AGENT.replace("x86_64", "armv7l"), ARM64_HINTS],
        ["Linux unsupported architecture in user agent", CHROMIUM_LINUX_AGENT.replace("x86_64", "riscv64")],
        ["Windows ARM32 hint", WINDOWS_AGENT, { ...ARM64_HINTS, "Sec-CH-UA-Bitness": '"32"' }],
        ["Linux unsupported architecture hint", CHROMIUM_LINUX_AGENT, { ...X64_HINTS, "Sec-CH-UA-Arch": '"riscv"' }],
        ["Linux 32-bit", FIREFOX_LINUX_AGENT.replace("x86_64", "i686")],
        ["Linux 32-bit hint", CHROMIUM_LINUX_AGENT, { ...X64_HINTS, "Sec-CH-UA-Bitness": '"32"' }],
        ["missing user agent"],
        ["unrecognized user agent", "curl/8.12.1"],
    ];
    for (const [name, agent, hints] of cases) {
        const headers = agent ? { "User-Agent": agent, ...hints } : undefined;
        const response = await request("/", "GET", "ORD", headers);
        assert.equal(response.headers.get("Critical-CH"), null, name);
        const page = await response.text();
        assert.doesNotMatch(page, /aria-labelledby="recommended"|class="recommended-download"/, name);
        assert.match(page, /Official downloads are available for Windows and Linux\./, name);
        assert.ok(page.includes('href="' + REPOSITORY + '">Source repository'), name);
        assert.match(page, /<\/header>\s*<section aria-labelledby="downloads">\s*<div class="section-heading">\s*<h2 id="downloads">Downloads<\/h2>/, name);
        assertDownloadCards(page, name, ALL_PACKAGES);
    }
});

test("offers both ARM64 downloads once the cached x64-only release expires", async () => {
    const tag = "v3.0.3+build.1";
    const metadata = release(tag, ALL_PACKAGES);
    for (const [agent, path, format] of [
        [FIREFOX_WINDOWS_AGENT, "/download/windows", "ZIP"],
        [FIREFOX_LINUX_AGENT, "/download/linux", "AppImage"],
    ]) {
        const page = await (await request("/", "GET", "ORD", { "User-Agent": agent })).text();
        assert.deepEqual(recommendationLinks(page), [[path, "x64", format]], agent);
        assert.match(page, /<h2 id="downloads">All downloads<\/h2>/, agent);
        assertDownloadCards(page, agent);

        const armPage = await (await request("/", "GET", "ORD", { "User-Agent": agent, ...ARM64_HINTS })).text();
        assert.doesNotMatch(armPage, /aria-labelledby="recommended"/, agent);
        assert.match(armPage, /<h2 id="downloads">Downloads<\/h2>/, agent);
        assertDownloadCards(armPage, agent);
    }
    github = async () => Response.json(metadata);
    assertUnavailable(await request("/download/windows-arm64"), 60);
    assert.equal(requests.length, 1);
    now += 600_000;
    const cases = [
        [WINDOWS_AGENT, ARM64_HINTS, [["/download/windows-arm64", "Download for Windows", "ARM64 · ZIP"]]],
        [CHROMIUM_LINUX_AGENT, ARM64_HINTS, [["/download/linux-arm64", "Download for Linux", "ARM64 · AppImage"]]],
        [CHROMIUM_LINUX_AGENT.replace("x86_64", "aarch64"), ARM64_HINTS, [["/download/linux-arm64", "Download for Linux", "ARM64 · AppImage"]]],
        [WINDOWS_AGENT, X64_HINTS, [["/download/windows", "Download for Windows", "x64 · ZIP"]]],
        [CHROMIUM_LINUX_AGENT, X64_HINTS, [["/download/linux", "Download for Linux", "x64 · AppImage"]]],
        [MAC_AGENT, {}, []],
        [FIREFOX_WINDOWS_AGENT, {}, [["/download/windows", "x64", "ZIP"], ["/download/windows-arm64", "ARM64", "ZIP"]]],
        [FIREFOX_LINUX_AGENT, {}, [["/download/linux", "x64", "AppImage"], ["/download/linux-arm64", "ARM64", "AppImage"]]],
    ];
    for (const [agent, hints, recommended] of cases) {
        const page = await (await request("/", "GET", "ORD", { "User-Agent": agent, ...hints })).text();
        assert.ok(page.includes(`Latest stable release <strong>${tag}</strong>`));
        assert.deepEqual(recommendationLinks(page), recommended, agent);
        assertDownloadCards(page, agent, ALL_PACKAGES);
        for (const [, , , platform, detail] of ARM64_PACKAGES) {
            assert.ok(page.includes(`<strong>${platform}</strong><span class="detail">${detail}</span>`));
        }
    }
    for (const [index, [path]] of ALL_PACKAGES.entries()) {
        const response = await request(path, "HEAD");
        assertRedirect(response, metadata.assets[index].browser_download_url);
        assert.equal(response.body, null);
    }
    assert.equal(requests.length, 2);
});

test("only highlights validated packages from incomplete release metadata", async () => {
    const metadata = release("v3.0.3", ALL_PACKAGES);
    const [, , linux] = metadata.assets;
    metadata.assets.shift();
    linux.browser_download_url = "https://example.invalid/";
    github = async () => Response.json(metadata);

    const cases = [
        [FIREFOX_WINDOWS_AGENT, {}, [["/download/windows-arm64", "ARM64", "ZIP"]]],
        [FIREFOX_LINUX_AGENT, {}, [["/download/linux-arm64", "ARM64", "AppImage"]]],
        [WINDOWS_AGENT, X64_HINTS, []],
        [CHROMIUM_LINUX_AGENT, X64_HINTS, []],
        [MAC_AGENT, {}, []],
    ];
    for (const [agent, hints, expected] of cases) {
        const page = await (await request("/", "GET", "ORD", { "User-Agent": agent, ...hints })).text();
        assert.match(page, /Latest stable release <strong>v3\.0\.3<\/strong>/, agent);
        assert.deepEqual(recommendationLinks(page), expected, agent);
        assert.equal(page.includes('aria-labelledby="recommended"'), expected.length > 0, agent);
        assert.ok(page.includes(`<h2 id="downloads">${expected.length ? "All downloads" : "Downloads"}</h2>`), agent);
        assertDownloadCards(page, agent, ALL_PACKAGES);
    }
    for (const [path, rid] of ARM64_PACKAGES) {
        assertRedirect(await request(path), metadata.assets.find(asset => asset.name.includes(`_${rid}_`)).browser_download_url);
    }
    assert.equal(writes.length, 0);
});

test("missing, malformed, duplicate and invalid ARM64 assets leave other downloads available and cached", async () => {
    const variants = [
        assets => assets.splice(1, 1),
        assets => { delete assets[1].state; },
        assets => { assets[1].browser_download_url = {}; },
        assets => { assets[1].browser_download_url = assets[0].browser_download_url; },
        assets => { assets[1].state = "starter"; },
        assets => { assets[1] = null; },
        assets => assets.push({ ...assets[1], state: null }),
    ];
    for (const change of variants) {
        entries.clear();
        requests.length = 0;
        const metadata = release("v3.0.3", ALL_PACKAGES);
        change(metadata.assets);
        github = async () => Response.json(metadata);
        const page = await (await request("/", "GET", "ORD", { "User-Agent": WINDOWS_AGENT, ...ARM64_HINTS })).text();
        assert.doesNotMatch(page, /class="recommended-download"/);
        const packages = ALL_PACKAGES.filter(item => item !== ARM64_PACKAGES[0]);
        assertDownloadCards(page, "invalid Windows ARM64 card is omitted", packages);
        const armAgent = await (await request("/", "GET", "ORD", { "User-Agent": FIREFOX_WINDOWS_ARM64_AGENT })).text();
        assert.doesNotMatch(armAgent, /aria-labelledby="recommended"/);
        assert.match(armAgent, /<h2 id="downloads">Downloads<\/h2>/);
        assertDownloadCards(armAgent, "invalid Windows ARM64 card is omitted for the ARM64 user agent", packages);
        const unknownArch = await (await request("/", "GET", "ORD", { "User-Agent": FIREFOX_WINDOWS_AGENT })).text();
        assert.deepEqual(recommendationLinks(unknownArch), [["/download/windows", "x64", "ZIP"]]);
        assert.doesNotMatch(unknownArch, /href="\/download\/windows-arm64"/);
        assertUnavailable(await request("/download/windows-arm64"), 60);
        for (const [path, rid] of [...PACKAGES, ARM64_PACKAGES[1]]) {
            assertRedirect(await request(path), metadata.assets.find(asset => asset?.name.includes(`_${rid}_`)).browser_download_url);
        }
        assert.equal(requests.length, 1);
    }
});

test("redirects landing page aliases to the canonical URL without fetching GitHub", async () => {
    for (const path of ["/download", "/download/", "/download/index.html?source=bookmark"]) {
        const response = await request(path);
        assertRedirect(response, `${SITE}/`);
        assert.equal(response.headers.get("Accept-CH"), null);
    }
    assert.equal(requests.length, 0);
});

test("keeps the recommendation and all links available when GitHub is unreachable", async () => {
    github = async () => { throw new TypeError("upstream connection failed"); };
    const cases = [
        [WINDOWS_AGENT, X64_HINTS, [["/download/windows", "Download for Windows", "x64 · ZIP"]]],
        [CHROMIUM_LINUX_AGENT, X64_HINTS, [["/download/linux", "Download for Linux", "x64 · AppImage"]]],
        [MAC_AGENT, {}, []],
        [FIREFOX_WINDOWS_AGENT, {}, []],
        [FIREFOX_LINUX_AGENT, {}, []],
        [FIREFOX_WINDOWS_ARM64_AGENT, {}, []],
        [FIREFOX_LINUX_ARM64_AGENT, {}, []],
        [WINDOWS_AGENT, { "Sec-CH-UA-Arch": '"x86"' }, []],
        [WINDOWS_AGENT, ARM64_HINTS, []],
    ];
    for (const [agent, hints, expected] of cases) {
        const response = await request("/", "GET", "ORD", { "User-Agent": agent, ...hints });
        assert.equal(response.status, 200, agent);
        const page = await response.text();
        assert.deepEqual(recommendationLinks(page), expected, agent);
        assert.equal(page.includes('aria-labelledby="recommended"'), expected.length > 0, agent);
        assertDownloadCards(page, agent);
        assert.ok(page.includes(`href="${RELEASES}"`), agent);
        assert.doesNotMatch(page, /Latest stable release|upstream connection failed/, agent);
    }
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
    for (const path of ["/download/unknown", "/download/windows/", "/download/.release-metadata", "/download/.release-cooldown"]) {
        assert.equal((await request(path)).status, 404);
    }
    const response = await request("/download/windows", "POST");
    assert.equal(response.status, 405);
    assert.equal(response.headers.get("Allow"), "GET, HEAD");
    assert.equal(requests.length, 0);
});

test("HEAD preserves GET status and headers without a response body", async () => {
    const headers = { "User-Agent": WINDOWS_AGENT };
    for (const path of ["/", "/download/", "/download/latest", "/download/windows", "/download/unknown"]) {
        const get = await request(path, "GET", "ORD", headers);
        const head = await request(path, "HEAD", "ORD", headers);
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

test("authenticates only to GitHub's latest API and caches metadata without credentials for ten minutes", async () => {
    github = async () => Response.json({ ...release(), ignored: TEST_TOKEN }, { headers: { "X-Test": TEST_TOKEN } });
    const landing = await request("/");
    assert.ok(!(await landing.text()).includes(TEST_TOKEN));
    for (const [path] of PACKAGES) {
        const response = await request(path);
        assert.equal(response.status, 302);
        assert.ok(!JSON.stringify([...response.headers]).includes(TEST_TOKEN));
    }
    assert.equal(requests.length, 1);
    const [{ url, options }] = requests;
    assert.equal(url, LATEST_API);
    const headers = new Headers(options.headers);
    assert.equal(headers.get("Accept"), "application/vnd.github+json");
    assert.equal(headers.get("User-Agent"), "sip-tool-downloads");
    assert.equal(headers.get("X-GitHub-Api-Version"), "2026-03-10");
    assert.equal(headers.get("Authorization"), `Bearer ${TEST_TOKEN}`);
    assert.equal(options.redirect, "manual");
    assert.equal(writes.length, 1);
    assert.equal(writes[0].cacheControl, "max-age=600");
    const cached = entries.get(METADATA_KEY).response;
    assert.ok(!(await cached.text()).includes(TEST_TOKEN));
    assert.ok(!JSON.stringify([...cached.headers]).includes(TEST_TOKEN));
});

test("keeps the landing page and latest link available without a configured token", async () => {
    delete env.GITHUB_TOKEN;
    for (const token of [undefined, "", " \t"]) {
        if (token !== undefined) env.GITHUB_TOKEN = token;
        assertUnavailable(await request("/download/windows"), 60);
        const landing = await request("/");
        assert.equal(landing.status, 200);
        const page = await landing.text();
        assert.ok(page.includes(`href="${RELEASES}"`));
        assert.ok(page.includes(`href="${REPOSITORY}"`));
        assert.doesNotMatch(page, /Latest stable release/);
        assertRedirect(await request("/download/latest"), `${RELEASES}/latest`);
    }
    assert.equal(requests.length, 0);
});

test("uses valid cached metadata until expiry when the token is missing or rejected", async () => {
    const location = release().assets[0].browser_download_url;
    assertRedirect(await request("/download/windows"), location);
    delete env.GITHUB_TOKEN;
    assertRedirect(await request("/download/windows"), location);
    env.GITHUB_TOKEN = TEST_TOKEN;
    github = async () => Response.json({ message: TEST_TOKEN }, { status: 401 });
    assertRedirect(await request("/download/windows"), location);
    assert.equal(requests.length, 1);

    now += 600_000;
    const response = await request("/download/windows");
    assertUnavailable(response, 60);
    assert.ok(!(await response.text()).includes(TEST_TOKEN));
    assert.equal(requests.length, 2);
    assert.equal(writes.length, 1);
    assert.equal(cooldown.storage.size, 0);
});

test("does not follow an upstream redirect or send credentials to its destination", async () => {
    github = async () => new Response(null, { status: 307, headers: { Location: `https://example.invalid/${TEST_TOKEN}` } });
    const response = await request("/download/windows");
    assertUnavailable(response, 60);
    assert.ok(!(await response.text()).includes(TEST_TOKEN));
    assert.deepEqual(requests.map(({ url }) => url), [LATEST_API]);
    assert.equal(requests[0].options.redirect, "manual");
});

test("ignores the old anonymous cooldown and records authenticated rate limits without credentials", async () => {
    const anonymous = env.RELEASE_COOLDOWN.getByName("ORD");
    const previousDeadline = now + 3_600_000;
    anonymous.storage.set("deadline", previousDeadline);
    github = async () => new Response(TEST_TOKEN, { status: 429, headers: { "Retry-After": "120" } });

    assertUnavailable(await request("/download/windows"), 120);
    assertUnavailable(await request("/download/windows"), 120);
    assert.equal(requests.length, 1);
    assert.equal(new Headers(requests[0].options.headers).get("Authorization"), `Bearer ${TEST_TOKEN}`);
    assert.deepEqual([...cooldown.storage], [["deadline", now + 120_000]]);
    assert.deepEqual([...anonymous.storage], [["deadline", previousDeadline]]);
    assert.equal(writes.length, 0);
});

test("refreshes an expired or corrupt cache entry", async () => {
    await request("/download/windows");
    const { key } = writes[0];
    const next = release("v3.1.0");
    github = async () => Response.json(next);
    now += 599_000;
    assertRedirect(await request("/download/linux"), release().assets[1].browser_download_url);
    now += 1000;
    assertRedirect(await request("/download/linux"), next.assets[1].browser_download_url);
    assert.equal(requests.length, 2);

    for (const response of [new Response("{"), Response.json({ tag_name: next.tag_name }), Response.json({ ...next, assets: [] })]) {
        entries.set(key, { response, expires: now + 600_000 });
        assertRedirect(await request("/download/linux"), next.assets[1].browser_download_url);
    }
    assert.equal(requests.length, 5);
    assert.ok(writes.every(write => write.key === key));
});

test("handles ordinary GitHub errors, invalid JSON and invalid metadata without caching", async () => {
    const reset = String(now / 1000 + 120);
    const responses = [
        () => new Response(null, { status: 302, headers: { Location: "https://example.invalid/" } }),
        () => new Response("private upstream details", { status: 500, headers: { "Retry-After": "90" } }),
        () => new Response(null, { status: 403 }),
        () => new Response("{", { status: 403 }),
        () => new Response(null, { status: 403, headers: { "X-RateLimit-Reset": reset } }),
        () => Response.json({ message: "Resource not accessible" }, {
            status: 403, headers: { "X-RateLimit-Remaining": "1", "X-RateLimit-Reset": reset },
        }),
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

test("waits for the 429 cooldown write and shares it across downloads and the landing page", async () => {
    github = async () => new Response(null, { status: 429, headers: { "Retry-After": "120" } });
    const fetchCooldown = cooldown.fetch;
    cooldown.fetch = async (url, options) => {
        await setImmediate();
        return fetchCooldown(url, options);
    };

    const initial = await worker.fetch(incomingRequest("/download/windows"), env, { waitUntil() {} });
    assertUnavailable(initial, 120);
    assert.ok((await initial.text()).includes(RELEASES));
    assert.equal(cooldown.storage.get("deadline"), now + 120_000);

    now += 20_250;
    for (const [path] of PACKAGES) assertUnavailable(await request(path), 100);
    const head = await request("/download/linux?source=bookmark", "HEAD");
    assertUnavailable(head, 100);
    assert.deepEqual([...head.headers], [...(await request("/download/linux")).headers]);
    assert.equal(head.body, null);

    const landing = await request("/");
    assert.equal(landing.status, 200);
    assert.equal(landing.headers.get("Cache-Control"), "no-store");
    const page = await landing.text();
    assert.ok(page.includes(`href="${RELEASES}"`));
    assert.doesNotMatch(page, /Latest stable release/);
    assertRedirect(await request("/download/latest", "HEAD"), `${RELEASES}/latest`);
    assert.equal(requests.length, 1);
    assert.equal(writes.length, 0);

    const next = release("v3.1.0");
    github = async () => Response.json(next);
    now += 99_749;
    assertUnavailable(await request("/download/linux"), 1);
    assert.equal(requests.length, 1);
    now += 1;
    assertRedirect(await request("/download/linux"), next.assets[1].browser_download_url);
    assert.match(await (await request("/")).text(), /Latest stable release <strong>v3\.1\.0<\/strong>/);
    assert.equal(requests.length, 2);
    assert.deepEqual(writes, [{ key: METADATA_KEY, cacheControl: "max-age=600" }]);
});

test("uses the longer of the applicable Retry-After and primary reset deadlines", async () => {
    const reset = String(now / 1000 + 180);
    const exhausted = { "X-RateLimit-Remaining": "0", "X-RateLimit-Reset": reset };
    const cases = [
        [403, { "Retry-After": "45", "X-RateLimit-Remaining": "1", "X-RateLimit-Reset": reset }, 45],
        [403, exhausted, 180],
        [403, { ...exhausted, "Retry-After": "120" }, 180],
        [429, { ...exhausted, "Retry-After": "240" }, 240],
        [429, { ...exhausted, "Retry-After": "invalid" }, 180],
        [429, { "Retry-After": new Date(now + 90_000).toUTCString() }, 90],
    ];
    for (const [status, headers, seconds] of cases) {
        cooldown.storage.clear();
        github = async () => new Response(null, { status, headers });
        assertUnavailable(await request("/download/windows"), seconds, JSON.stringify({ status, headers }));
        assert.equal(cooldown.storage.get("deadline"), now + seconds * 1000);
    }
});

test("uses a 60-second cooldown when throttling has no usable timing", async () => {
    const retryAfterValues = ["", "0", "-9999", "1.5", "1e3", "120, 240", "9007199254740991",
        new Date(now - 1000).toUTCString(), new Date(now + 120_000).toISOString()];
    const headers = [
        {},
        ...retryAfterValues.map(value => ({ "Retry-After": value })),
        { "X-RateLimit-Reset": String(now / 1000 + 120) },
        { "X-RateLimit-Remaining": "0.0", "X-RateLimit-Reset": String(now / 1000 + 120) },
        { "X-RateLimit-Remaining": "0" },
        { "X-RateLimit-Remaining": "0", "X-RateLimit-Reset": "invalid" },
        { "X-RateLimit-Remaining": "0", "X-RateLimit-Reset": String(now / 1000) },
    ];
    for (const values of headers) {
        cooldown.storage.clear();
        github = async () => new Response(null, { status: 429, headers: values });
        assertUnavailable(await request("/download/linux"), 60, JSON.stringify(values));
        assert.equal(cooldown.storage.get("deadline"), now + 60_000);
    }

    cooldown.storage.clear();
    github = async () => Response.json({ message: "You have exceeded a secondary rate limit." }, { status: 403 });
    assertUnavailable(await request("/download/linux"), 60);
    assert.equal(cooldown.storage.get("deadline"), now + 60_000);
});

test("uses valid cached metadata during a cooldown and checks the cooldown if metadata is corrupt", async () => {
    await request("/download/windows");
    cooldown.storage.set("deadline", now + 90_000);
    assertRedirect(await request("/download/linux"), release().assets[1].browser_download_url);
    assert.match(await (await request("/")).text(), /Latest stable release/);

    entries.set(METADATA_KEY, { response: new Response("{"), expires: now + 600_000 });
    assertUnavailable(await request("/download/linux"), 90);
    assert.equal(requests.length, 1);
    assert.deepEqual(writes, [{ key: METADATA_KEY, cacheControl: "max-age=600" }]);
});

test("ignores invalid or expired cooldown deadlines in storage", async () => {
    for (const deadline of ["{", String(now + 10_000), now]) {
        entries.clear();
        cooldown.storage.set("deadline", deadline);
        assertRedirect(await request("/download/linux"), release().assets[1].browser_download_url);
    }
    assert.equal(requests.length, 3);
});

test("keeps a longer cooldown already recorded by another in-flight request", async () => {
    const started = Promise.withResolvers();
    const finish = Promise.withResolvers();
    github = async () => {
        if (requests.length === 1) {
            started.resolve();
            await finish.promise;
            return new Response(null, { status: 429, headers: { "Retry-After": "30" } });
        }
        return new Response(null, { status: 429, headers: { "Retry-After": "120" } });
    };

    const short = request("/download/windows");
    await started.promise;
    assertUnavailable(await request("/download/linux"), 120);
    finish.resolve();
    assertUnavailable(await short, 120);
    assertUnavailable(await request("/download/windows"), 120);
    assert.equal(requests.length, 2);
});

test("keeps the longer cooldown when two cold requests overlap", { timeout: 3000 }, async () => {
    const savingShort = Promise.withResolvers();
    const savedLong = Promise.withResolvers();
    const fetchCooldown = cooldown.fetch;
    cooldown.fetch = async (url, options) => {
        if (JSON.parse(options.body) === now + 30_000) {
            savingShort.resolve();
            await savedLong.promise;
        }
        return fetchCooldown(url, options);
    };
    github = async () => new Response(null, {
        status: 429,
        headers: { "Retry-After": requests.length === 1 ? "30" : "120" },
    });

    const short = request("/download/windows");
    await savingShort.promise;
    try {
        assertUnavailable(await request("/download/linux"), 120);
    } finally {
        savedLong.resolve();
    }
    assertUnavailable(await short, 120);

    now += 30_000;
    assertUnavailable(await request("/download/windows"), 90);
    assert.equal(requests.length, 2);

    github = async () => Response.json(release());
    assertRedirect(await request("/download/windows", "GET", "IAD"), release().assets[0].browser_download_url);
    assert.equal(requests.length, 3);
});

test("preserves the GitHub retry interval when cache or cooldown storage fails", async () => {
    github = async () => new Response(null, { status: 429, headers: { "Retry-After": "120" } });
    const unavailable = async () => { throw new Error("cache unavailable"); };
    const match = cache.match;
    cache.match = unavailable;
    assertUnavailable(await request("/download/windows"), 120);
    cache.match = match;
    assertUnavailable(await request("/download/linux"), 120);
    assert.equal(requests.length, 1);

    cooldown.storage.clear();
    const fetchCooldown = cooldown.fetch;
    cooldown.fetch = (url, options) => JSON.parse(options.body) ? unavailable() : fetchCooldown(url, options);
    assertUnavailable(await request("/download/linux"), 120);
    cooldown.fetch = unavailable;
    assertUnavailable(await request("/download/windows"), 120);
    assert.equal(requests.length, 3);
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
    assert.match(config, /^\[secrets\]\r?\nrequired = \["GITHUB_TOKEN"\]$/m);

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
