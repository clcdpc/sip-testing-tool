const REPOSITORY = "clcdpc/sip-testing-tool";
const REPOSITORY_URL = `https://github.com/${REPOSITORY}`;
const RELEASES_URL = `${REPOSITORY_URL}/releases`;
const LATEST_RELEASE_URL = `${RELEASES_URL}/latest`;
const RELEASE_API_URL = `https://api.github.com/repos/${REPOSITORY}/releases/latest`;
const SITE_URL = "https://siptool.clcohio.org";
const CACHE_KEY = `${SITE_URL}/download/.release-metadata`;
const CACHE_TTL = 600;
const DEFAULT_RETRY_AFTER = 60;
const UPSTREAM_TIMEOUT = 3000;
const ARCHITECTURE_HINTS = "Sec-CH-UA-Arch, Sec-CH-UA-Bitness";

// The stable subset of build/ReleaseVersion.ps1, including optional SemVer build metadata.
const STABLE_TAG = /^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/;
const DESKTOP_DOWNLOADS = [
    { path: "/download/windows", platform: "Windows", architecture: "x64", format: "ZIP", rid: "win-x64", extension: "zip" },
    { path: "/download/windows-arm64", platform: "Windows", architecture: "ARM64", format: "ZIP", rid: "win-arm64", extension: "zip", optional: true },
    { path: "/download/linux", platform: "Linux", architecture: "x64", format: "AppImage", rid: "linux-x64", extension: "AppImage" },
    { path: "/download/linux-arm64", platform: "Linux", architecture: "ARM64", format: "AppImage", rid: "linux-arm64", extension: "AppImage", optional: true },
];
const COMMAND_LINE_PRODUCTS = [
    {
        id: "console", name: "SIP Console", prefix: "SIP-Console", project: "sip-console",
        description: "Standalone command-line SIP testing, automation, and PRTG monitoring. Includes the .NET runtime and runs independently of the desktop app.",
    },
    {
        id: "mock-server", name: "SIP Mock Server", prefix: "SIP-Mock-Server", project: "sip-mock-server",
        description: "Local SIP2 simulation for development, testing, demos, and screenshots. The Standard and Polaris profiles use fictional library data.",
    },
].map(product => ({
    ...product,
    downloads: DESKTOP_DOWNLOADS.map(({ rid, platform, architecture }) => ({
        path: `/download/${product.id}/${rid}`, prefix: product.prefix, rid, platform, architecture,
        extension: platform === "Windows" ? "zip" : "tar.gz",
    })),
}));
const DOWNLOADS = [...DESKTOP_DOWNLOADS, ...COMMAND_LINE_PRODUCTS.flatMap(product => product.downloads)];
const RETIRED_DOWNLOADS = new Set([
    "/download/mac-arm64", "/download/mac-x64",
    "/download/console/osx-arm64", "/download/console/osx-x64",
    "/download/mock-server/osx-arm64", "/download/mock-server/osx-x64",
]);

async function readRelease(response) {
    if (!response?.ok) return null;
    const { tag_name, draft, prerelease, assets } = await response.json() ?? {};
    if (draft !== false || prerelease !== false || typeof tag_name !== "string" ||
        !STABLE_TAG.test(tag_name) || !Array.isArray(assets)) {
        return null;
    }
    const release = {
        tag_name, draft, prerelease,
        assets: assets.filter(asset => typeof asset?.name === "string" && asset.name.length > 0)
            .map(({ name, state, browser_download_url }) => ({
                name,
                state: typeof state === "string" ? state : null,
                browser_download_url: typeof browser_download_url === "string" ? browser_download_url : null,
            })),
    };
    const wellFormed = release.assets.length === assets.length &&
        release.assets.every(asset => asset.state !== null && asset.browser_download_url !== null);
    return wellFormed || hasRequiredDownloads(release) ? release : null;
}

function assetLocation(release, download) {
    const tag = release.tag_name;
    const filename = `${download.prefix ?? "SIP-Testing-Tool"}_${download.rid}_${tag}.${download.extension}`;
    const matches = release.assets.filter(asset => asset.name === filename);
    if (matches.length !== 1 || matches[0].state !== "uploaded") return null;

    const location = matches[0].browser_download_url;
    const expected = `${RELEASES_URL}/download/${tag}/${filename}`;
    // Build metadata's plus sign may be URL-encoded in either path segment.
    return typeof location === "string" && location.replace(/%2b/gi, "+") === expected ? location : null;
}

function hasRequiredDownloads(release) {
    return release && DESKTOP_DOWNLOADS.every(download => download.optional || assetLocation(release, download));
}

function futureDeadline(deadline, now) {
    return Number.isSafeInteger(deadline) && deadline > now ? deadline : 0;
}

function secondsRemaining(deadline) {
    return Math.max(0, Math.ceil((deadline - Date.now()) / 1000));
}

function retryAfterDeadline(value, now) {
    if (/^\d+$/.test(value)) return now + Number(value) * 1000;
    const date = new Date(value);
    // Round-trip the HTTP date because Date accepts other date formats and rolls over invalid days.
    return date.toUTCString() === value ? date.getTime() : 0;
}

async function rateLimitDeadline(response) {
    const { status, headers } = response;
    if (status !== 429 && status !== 403) return 0;

    const retryAfter = headers.get("Retry-After");
    const exhausted = /^0+$/.test(headers.get("X-RateLimit-Remaining"));
    if (status === 403 && retryAfter === null && !exhausted) {
        const error = await response.json().catch(() => null);
        if (typeof error?.message !== "string" ||
            !/\b(?:secondary rate limit|api rate limit exceeded)\b/i.test(error.message)) return 0;
    }

    const now = Date.now();
    const reset = headers.get("X-RateLimit-Reset");
    const resetAt = exhausted && /^\d+$/.test(reset) ? Number(reset) * 1000 : 0;
    return Math.max(futureDeadline(retryAfterDeadline(retryAfter, now), now), futureDeadline(resetAt, now)) ||
        now + DEFAULT_RETRY_AFTER * 1000;
}

export class ReleaseCooldown {
    constructor(context) {
        this.storage = context.storage.kv;
    }

    async fetch(request) {
        const proposed = await request.json();
        const now = Date.now();
        // Synchronous storage keeps the comparison and write together across requests.
        const current = futureDeadline(this.storage.get("deadline"), now);
        const deadline = Math.max(current, futureDeadline(proposed, now));
        if (deadline > current) this.storage.put("deadline", deadline);
        return Response.json(deadline);
    }
}

async function cooldownDeadline(namespace, name, proposed = 0) {
    try {
        const stub = namespace.getByName(name);
        const response = await stub.fetch("https://release-cooldown/", {
            method: "POST",
            body: JSON.stringify(proposed),
        });
        if (response.ok) return Math.max(proposed, futureDeadline(await response.json(), Date.now()));
    } catch {
        // A storage failure still leaves GitHub's deadline in force for this response.
    }
    return proposed;
}

async function latestRelease(request, env, context) {
    let cache;
    try {
        cache = await caches.open("sip-tool-downloads");
        const cached = await readRelease(await cache.match(CACHE_KEY));
        if (hasRequiredDownloads(cached)) return { release: cached };
    } catch {
        // A cache failure is a miss.
    }

    const token = env.GITHUB_TOKEN?.trim();
    if (!token) return {};

    // Anonymous rate limits belong to the previous Durable Object names.
    const cooldownName = `authenticated:${request.cf?.colo ?? "local"}`;
    const cooldown = env.RELEASE_COOLDOWN;
    const cooldownUntil = await cooldownDeadline(cooldown, cooldownName);
    if (cooldownUntil) return { cooldownUntil };

    let release;
    try {
        const upstream = await fetch(RELEASE_API_URL, {
            headers: {
                Accept: "application/vnd.github+json",
                Authorization: `Bearer ${token}`,
                "User-Agent": "sip-tool-downloads",
                "X-GitHub-Api-Version": "2026-03-10",
            },
            cache: "no-store",
            redirect: "manual",
            signal: AbortSignal.timeout(UPSTREAM_TIMEOUT),
        });
        const deadline = await rateLimitDeadline(upstream);
        if (deadline) return { cooldownUntil: await cooldownDeadline(cooldown, cooldownName, deadline) };
        release = await readRelease(upstream);
    } catch {
        return {};
    }

    if (cache && hasRequiredDownloads(release)) {
        try {
            const response = Response.json(release, { headers: { "Cache-Control": `max-age=${CACHE_TTL}` } });
            context.waitUntil(cache.put(CACHE_KEY, response).catch(() => {}));
        } catch {
            // Cache writes are best effort.
        }
    }
    return { release };
}

function downloadRecommendation(headers) {
    const agent = headers.get("User-Agent") ?? "";
    // Mobile browsers can report desktop tokens such as Linux or Macintosh.
    if (headers.get("Sec-CH-UA-Mobile") === "?1" ||
        /\b(?:Android|iPhone|iPad|iPod|Mobile|Windows Phone|CrOS)\b/i.test(agent)) return {};

    const os = /\b(Windows NT|Linux)\b/i.exec(agent)?.[1].toLowerCase();
    const platform = { "windows nt": "Windows", linux: "Linux" }[os];
    const platformHint = headers.get("Sec-CH-UA-Platform");
    if (!platform || (platformHint && platformHint !== `"${platform}"`)) return {};

    const architecture = headers.get("Sec-CH-UA-Arch");
    const bitness = headers.get("Sec-CH-UA-Bitness");
    if ((architecture && architecture !== '""' && architecture !== '"x86"' && architecture !== '"arm"') ||
        (bitness && bitness !== '""' && bitness !== '"64"')) return {};
    if (/\b(?:arm(?:v\d\w*|hf|el)?|i[3-6]86|x86(?!-64)|Win32|ia64|s390x?|(?:loongarch|mips|ppc|riscv|sparc)\w*)\b/i.test(agent)) return {};
    const arm64Agent = /\b(?:aarch64|arm64)\b/i.test(agent);
    if (architecture === '"x86"' && arm64Agent) return {};
    const packageArchitecture = { '"x86"': "x64", '"arm"': "ARM64" }[architecture];
    return {
        platform,
        architecture: packageArchitecture ?? (arm64Agent ? "ARM64" : undefined),
        architectureConfirmed: Boolean(packageArchitecture) && bitness === '"64"',
        needsArchitecture: architecture === null || bitness === null,
    };
}

function commandLineSection(product, release, platform) {
    const available = release ? product.downloads.filter(download => assetLocation(release, download)) : [];
    available.sort((left, right) => Number(right.platform === platform) - Number(left.platform === platform));
    return `<section class="command-line" aria-labelledby="${product.id}">
            <h2 id="${product.id}">${product.name}</h2>
            <p class="detail">${product.description}</p>
            ${available.length ? `<ul role="list">${available.map(download =>
                `<li><a href="${download.path}">${download.platform} · ${download.architecture}</a></li>`).join("")}</ul>` : ""}
            ${available.length < product.downloads.length ? `<p class="detail">${available.length
                ? "Some platforms are unavailable in the latest stable release."
                : "Stable downloads are currently unavailable."}</p>` : ""}
            <a href="${REPOSITORY_URL}/blob/master/src/${product.project}/README.md">${product.name} usage guide</a>
        </section>`;
}

function landingPage(release, { platform, architecture, architectureConfirmed }) {
    const available = DESKTOP_DOWNLOADS.filter(download => !download.optional || (release && assetLocation(release, download)));
    const recommended = available.filter(download =>
        download.platform === platform && (!architecture || download.architecture === architecture) &&
        (release ? assetLocation(release, download) : architectureConfirmed));
    const title = recommended.length ? `Download for ${platform}` : "";
    const version = release ? `<p class="version">Latest stable release <strong>${release.tag_name}</strong></p>` : "";
    return `<!doctype html>
<html lang="en">
<head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>SIP Testing Tool</title>
    <link rel="canonical" href="${SITE_URL}/">
    <style>
        :root {
            color-scheme: light dark;
            --background: #f5f8fb; --text: #172b40; --muted: #475d72;
            --accent: #00655d; --border: #aabecb; --card: #fff; --hover: #e9f5f2;
            font: 100%/1.55 system-ui, sans-serif;
        }
        @media (prefers-color-scheme: dark) {
            :root {
                --background: #101b27; --text: #eef5fb; --muted: #b1c4d4;
                --accent: #7be1cf; --border: #5b7588; --card: #182838; --hover: #21394a;
            }
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--background); color: var(--text); }
        main { max-width: 44rem; margin: auto; padding: clamp(2.5rem, 9vw, 6rem) 1.25rem 2.5rem; }
        p { margin: 0; }
        .publisher { color: var(--accent); font-weight: 650; }
        h1 { font-size: clamp(2.2rem, 6vw, 3.6rem); line-height: 1.1; letter-spacing: -.045em; margin: .35rem 0 .75rem; }
        .description { color: var(--muted); font-size: 1.125rem; max-width: 38ch; }
        section { margin-top: 2.25rem; }
        .section-heading { display: flex; align-items: baseline; flex-wrap: wrap; gap: .25rem 1rem; }
        h2 { margin: 0; font-size: 1.25rem; }
        .version { color: var(--muted); overflow-wrap: anywhere; }
        ul { display: grid; gap: .75rem; list-style: none; margin: .85rem 0 0; padding: 0; }
        @media (min-width: 35rem) { ul { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
        a { color: var(--accent); text-underline-offset: .2em; }
        a:focus-visible { outline: 3px solid var(--accent); outline-offset: 4px; }
        .download {
            display: flex; justify-content: space-between; align-items: center; gap: .75rem;
            min-height: 4.75rem; padding: .75rem 1rem; background: var(--card); color: var(--text);
            border: 1px solid var(--border); border-radius: .5rem; text-decoration: none;
        }
        .download:hover { background: var(--hover); border-color: var(--accent); }
        .download:hover strong, .recommended-download:hover strong { text-decoration: underline; }
        .recommended-download { display: block; text-align: center; text-decoration: none; }
        .recommended-download strong {
            display: block; padding: .65rem 1rem; border-radius: .5rem;
            background: var(--accent); color: var(--background);
        }
        .recommended-download .detail { margin-top: .25rem; }
        .recommendation-note { margin-top: .5rem; }
        .detail { display: block; font-size: .94rem; color: var(--muted); }
        .arrow { color: var(--accent); font-size: 1.4rem; }
        .command-line { border-top: 1px solid var(--border); padding-top: 1rem; }
        .command-line p, .command-line > a { margin-top: .4rem; }
        .command-line > a { display: inline-block; }
        .command-line ul { grid-template-columns: repeat(auto-fit, minmax(8.5rem, 1fr)); gap: .2rem 1rem; margin-top: .5rem; }
        nav { display: flex; flex-wrap: wrap; gap: .5rem 1.25rem; margin-top: 1.5rem; }
    </style>
</head>
<body>
    <main>
        <header>
            <p class="publisher">Central Library Consortium</p>
            <h1>SIP Testing Tool</h1>
            <p class="description">Test SIP2 connections and commands. Official downloads are available for Windows and Linux.</p>
        </header>
        ${recommended.length ? `<section aria-labelledby="recommended">
            <div class="section-heading">
                <h2 id="recommended">${title}</h2>
                ${version}
            </div>
            <ul role="list">
                ${recommended.map(({ path, architecture, format }) => `<li>
                    <a class="recommended-download" href="${path}">
                        <strong>${architectureConfirmed ? title : architecture}</strong>
                        <span class="detail">${architectureConfirmed ? `${architecture} · ${format}` : format}</span>
                    </a>
                </li>`).join("\n                ")}
            </ul>
            ${recommended.length > 1 ? `<p class="detail recommendation-note">Choose the package that matches your system architecture.</p>` : ""}
        </section>` : ""}
        <section aria-labelledby="downloads">
            <div class="section-heading">
                <h2 id="downloads">${recommended.length ? "All downloads" : "Downloads"}</h2>
                ${recommended.length ? "" : version}
            </div>
            <ul role="list">
                ${available.map(({ path, platform, architecture, format }) => `<li>
                    <a class="download" href="${path}">
                        <span><strong>${platform}</strong><span class="detail">${architecture} · ${format}</span></span>
                        <span class="arrow" aria-hidden="true">↓</span>
                    </a>
                </li>`).join("\n                ")}
            </ul>
        </section>
        ${COMMAND_LINE_PRODUCTS.map(product => commandLineSection(product, release, platform)).join("\n        ")}
        <nav aria-label="GitHub">
            <a href="${RELEASES_URL}">GitHub release notes</a>
            <a href="${REPOSITORY_URL}">Source repository</a>
        </nav>
    </main>
</body>
</html>`;
}

export default {
    async fetch(request, env, context) {
        const { pathname } = new URL(request.url);
        const { method } = request;
        const respond = (body, status, headers = {}) => new Response(method === "HEAD" ? null : body, {
            status,
            headers: { "Cache-Control": "no-store", "Content-Type": "text/plain; charset=utf-8", ...headers },
        });

        if (method !== "GET" && method !== "HEAD") {
            return respond("Method not allowed.\n", 405, { Allow: "GET, HEAD" });
        }
        if (pathname === "/download/latest") {
            return respond(null, 302, { Location: LATEST_RELEASE_URL });
        }
        if (pathname === "/download" || pathname === "/download/" || pathname === "/download/index.html") {
            return respond(null, 302, { Location: `${SITE_URL}/` });
        }
        if (pathname === "/") {
            const recommendation = downloadRecommendation(request.headers);
            const { release } = await latestRelease(request, env, context);
            return respond(landingPage(release, recommendation), 200, {
                "Accept-CH": ARCHITECTURE_HINTS,
                ...(recommendation.needsArchitecture && { "Critical-CH": ARCHITECTURE_HINTS }),
                "Vary": `User-Agent, Sec-CH-UA-Platform, Sec-CH-UA-Mobile, ${ARCHITECTURE_HINTS}`,
                "Content-Type": "text/html; charset=utf-8",
                "Content-Security-Policy": "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'",
                "X-Content-Type-Options": "nosniff",
                "Referrer-Policy": "no-referrer",
            });
        }

        if (RETIRED_DOWNLOADS.has(pathname)) {
            return respond(`<!doctype html><html lang="en"><meta charset="utf-8"><title>Download retired</title>
<p>Official macOS distributions have been discontinued. Historical downloads are available on <a href="${RELEASES_URL}">GitHub Releases</a>.</p></html>`,
                410, { "Content-Type": "text/html; charset=utf-8" });
        }

        const download = DOWNLOADS.find(option => option.path === pathname);
        if (!download) return respond("Not found.\n", 404);

        const { release, cooldownUntil } = await latestRelease(request, env, context);
        const location = release && assetLocation(release, download);
        if (!location) {
            const retryAfter = cooldownUntil ? secondsRemaining(cooldownUntil) : DEFAULT_RETRY_AFTER;
            return respond(`Download temporarily unavailable. Try GitHub Releases.\n${RELEASES_URL}\n`, 503, {
                "Retry-After": String(retryAfter),
            });
        }
        return respond(null, 302, { Location: location });
    },
};
