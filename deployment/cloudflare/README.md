# SIP Testing Tool download Worker

The Worker serves the public landing page and resolves the four platform links against GitHub's designated latest stable release. Browsers download the original versioned packages directly from GitHub.

## Routes

Attach these Worker routes to the `clcohio.org` zone.

| Route | Behavior |
| --- | --- |
| `siptool.clcohio.org/` | Canonical landing page at `https://siptool.clcohio.org/` |
| `siptool.clcohio.org/download` | Redirects to the canonical landing page |
| `siptool.clcohio.org/download/*` | Handles `/download/`, `/download/index.html`, the platform links and `/download/latest` |

Select **Route** when adding each pattern. Routes leave IIS as the origin for unmatched requests, including `/setup.exe`, `/sip-testing-tool.application` and `/Application Files/*`. A Worker **Custom Domain** makes the Worker the origin for the hostname. [Cloudflare route setup](https://developers.cloudflare.com/workers/configuration/routing/routes/#set-up-a-route-in-the-dashboard)

Cloudflare matches the entire URL, including the query string. The exact routes for `/` and `/download` therefore send requests with query strings through normal IIS routing. The wildcard in `/download/*` covers `/download/` and deeper paths, with or without a query string. Use the platform paths as written, without a trailing slash. [Cloudflare route matching](https://developers.cloudflare.com/workers/configuration/routing/routes/#matching-behavior)

## Manual deployment

### Cloudflare dashboard

1. Open **Workers & Pages** in the Cloudflare dashboard. Select **Create application**, use the **Hello World** template, name the Worker `sip-tool-downloads` and deploy the starter Worker. [Cloudflare dashboard setup](https://developers.cloudflare.com/workers/versions-and-deployments/gradual-deployments/#via-the-cloudflare-dashboard)
2. Open the Worker and select **Edit code**. Replace the starter script with the full contents of [worker.js](worker.js), then select **Deploy**.
3. Record the ClickOnce responses listed under [Verify after deployment](#verify-after-deployment). Open the Worker's **Domains** tab (also labeled **Settings → Domains & Routes**). Select **Add → Route**, choose the `clcohio.org` zone and add each of the three patterns above. If the dashboard offers a route failure mode, choose **Fail open**. If the Free plan request limit is exceeded, these routes fall through to IIS. **Fail closed** would show a Cloudflare 1027 error for matching requests. [Route setup](https://developers.cloudflare.com/workers/configuration/routing/routes/#set-up-a-route-in-the-dashboard) · [Request limits](https://developers.cloudflare.com/workers/platform/limits/#request)
4. Run the verification below. In **Domains & Routes**, disable **workers.dev** and **Version URLs** (also labeled **Preview URLs**) so the production routes are the public entry points. [workers.dev settings](https://developers.cloudflare.com/workers/configuration/routing/workers-dev/#disabling-workersdev) · [Version URL settings](https://developers.cloudflare.com/workers/versions-and-deployments/version-urls/#enable-or-disable-version-urls)

### Wrangler

Record the ClickOnce responses listed below, then use Node.js and npm from `deployment/cloudflare` to deploy the same source manually. Authenticate in the Cloudflare account that manages `clcohio.org`.

```sh
npx wrangler@4 login
npx wrangler@4 deploy
```

[wrangler.toml](wrangler.toml) names the Worker, configures the routes and disables workers.dev and version URLs. Follow the same verification steps. [Wrangler configuration](https://developers.cloudflare.com/workers/wrangler/configuration/)

### Verify after deployment

- Open `https://siptool.clcohio.org/` and check the four options, current stable version, release notes and source links. Open `/download`, `/download/` and `/download/index.html` and confirm each redirects to `/`.
- Send a HEAD request with `curl -I` to each of `/download/windows`, `/download/linux`, `/download/mac-arm64` and `/download/mac-x64`. Expect HTTP 302, `Cache-Control: no-store`, and the corresponding versioned GitHub asset in `Location`. Repeat one with `?verify=1` and confirm the destination is identical. Follow a download link to confirm GitHub serves the file.
- Check that `/download/latest` redirects to the GitHub latest-release page and that an unknown path under `/download/` returns 404.
- Verify IIS still serves `/setup.exe`, `/sip-testing-tool.application` and a package file under `/Application%20Files/` referenced by the deployment manifest. Compare with their pre-deployment responses and check the deployment provider URL in the manifest.

### Rollback

Remove the three Worker routes from **Domains & Routes**. Requests resume normal IIS routing. Recheck the ClickOnce installer, manifest and referenced package file.

## Future releases

Publish a stable GitHub release with the existing versioned names. The Worker discovers it through GitHub's public latest-release API and caches complete, validated metadata for about 10 minutes per Cloudflare data center. A new stable release may take that long to appear at a given location. Download redirects carry `Cache-Control: no-store`. [GitHub latest-release API](https://docs.github.com/en/rest/releases/releases?apiVersion=2026-03-10#get-the-latest-release) · [Cloudflare Cache API](https://developers.cloudflare.com/workers/runtime-apis/cache/)

| Endpoint | Asset |
| --- | --- |
| `/download/windows` | `SIP-Testing-Tool_win-x64_v<version>.zip` |
| `/download/linux` | `SIP-Testing-Tool_linux-x64_v<version>.AppImage` |
| `/download/mac-arm64` | `SIP-Testing-Tool_osx-arm64_v<version>.zip` |
| `/download/mac-x64` | `SIP-Testing-Tool_osx-x64_v<version>.zip` |

If GitHub metadata is unavailable, the landing page omits the version and continues to show its links. An unavailable package returns 503 with a GitHub Releases fallback and a retry interval.

GitHub rate-limit responses create a separate cooldown entry. The Worker honors the later of the usable `Retry-After` and exhausted primary rate-limit reset deadlines, with a 60-second fallback when neither provides a future deadline. During the cooldown it serves valid cached metadata and skips requests to the GitHub metadata API. Any platform download returning 503 during the cooldown reports the remaining wait in `Retry-After`. `/download/latest` redirects directly to GitHub. [GitHub REST API rate limits](https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api#exceeding-the-rate-limit)

Both cache entries are best effort and local to individual Cloudflare data centers. Requests already in flight or handled by another data center can still reach GitHub.

The same Worker serves future releases automatically. Update it if the GitHub repository, naming convention, supported platforms, page design or relevant Cloudflare or GitHub APIs change.

## Local validation

From this directory, run `npm test` with Node.js 22 or newer. GitHub responses and the cache are mocked. The GitHub Actions workflow runs these same tests on Worker changes.

For a native runtime smoke test, start Wrangler locally in one terminal, then run the smoke test from a second terminal in this directory.

```sh
npx wrangler@4 dev --local --ip 127.0.0.1 --port 8787
npm run test:runtime
```

The smoke test checks redirects and HTTP behavior without following redirects or requesting GitHub metadata. Dashboard editor previews have limited cache behavior. Verify the production routes on the hostname after deployment. [Cloudflare Cache API availability](https://developers.cloudflare.com/workers/runtime-apis/cache/#background)
