using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Octokit;
using Octokit.Internal;

namespace Clc.Sip.Desktop.Services;

internal static class GitHubReleaseDiscovery
{
    // Like the desktop Updatum manager, discovery uses anonymous GitHub API requests.
    internal static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        DefaultRequestHeaders =
        {
            { "User-Agent", StageKit.Updatum.UpdatumManager.HttpClient.DefaultRequestHeaders.UserAgent.ToString() },
            { "Accept", "application/vnd.github.v3+json" }
        }
    };

    internal static async Task<List<Release>> GetAllAsync(HttpClient client, string repository, CancellationToken token)
    {
        var repo = new Uri("https://api.github.com/repos" + new Uri(repository).AbsolutePath);
        var releasesUrl = new Uri(repo.AbsoluteUri + "/releases");
        Uri page = releasesUrl;
        string? numberedPath = null;
        var releases = new List<Release>();
        var serializer = new SimpleJsonSerializer();
        var lastPage = 1;
        for (var number = 1; ; number++)
        {
            using var response = await client.GetAsync(page, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK) { throw new InvalidDataException("Incomplete release page."); }
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            releases.AddRange(ReadPage(body, serializer, releasesUrl));
            Uri? next = null;
            int? advertisedLast = null;
            foreach (var (relation, target, targetPage) in PageLinks(response, page))
            {
                if (!target.AbsolutePath.Equals(releasesUrl.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                {
                    // GitHub normally uses /repositories/{id}/releases in Link, even for a named request.
                    if (numberedPath == null && Regex.IsMatch(target.AbsolutePath, @"\A/repositories/[0-9]+/releases\z"))
                    {
                        var metadata = await client.GetStringAsync(repo, token).ConfigureAwait(false);
                        using var info = JsonDocument.Parse(metadata);
                        numberedPath = FormattableString.Invariant($"/repositories/{info.RootElement.GetProperty("id").GetInt64()}/releases");
                    }
                    if (target.AbsolutePath != numberedPath) { throw new InvalidDataException("Pagination changed repository."); }
                }
                switch (relation)
                {
                    case "next" when targetPage == number + 1: next = target; break;
                    case "prev" when targetPage == number - 1: break;
                    case "first" when targetPage == 1: break;
                    case "last" when targetPage >= number: advertisedLast = targetPage; break;
                    default: throw new InvalidDataException("Contradictory GitHub pagination link.");
                }
            }
            if (next != null && advertisedLast == number) { throw new InvalidDataException("Last page advertised a next page."); }
            lastPage = Math.Max(lastPage, advertisedLast ?? number);
            if (next == null)
            {
                if (lastPage > number) { throw new InvalidDataException("Missing next page in GitHub pagination."); }
                return releases;
            }
            token.ThrowIfCancellationRequested();
            page = next;
        }
    }

    private static Release[] ReadPage(string body, SimpleJsonSerializer serializer, Uri releasesUrl)
    {
        // Octokit supplies defaults for absent fields. Require the metadata used to select and download.
        using var json = JsonDocument.Parse(body);
        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (item.GetProperty("tag_name").ValueKind != JsonValueKind.String || item.GetProperty("id").GetInt64() <= 0)
            {
                throw new InvalidDataException("Invalid GitHub release metadata.");
            }
            item.GetProperty("draft").GetBoolean();
            item.GetProperty("prerelease").GetBoolean();
            var published = item.GetProperty("published_at");
            if (published.ValueKind != JsonValueKind.Null) { published.GetDateTimeOffset(); }
            foreach (var asset in item.GetProperty("assets").EnumerateArray())
            {
                var id = asset.GetProperty("id").GetInt64();
                var expectedUrl = FormattableString.Invariant($"{releasesUrl}/assets/{id}");
                if (string.IsNullOrEmpty(asset.GetProperty("name").GetString()) || id <= 0
                    || !asset.TryGetProperty("url", out var apiUrl) || apiUrl.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(apiUrl.GetString(), UriKind.Absolute, out var endpoint)
                    || !endpoint.AbsoluteUri.Equals(expectedUrl, StringComparison.OrdinalIgnoreCase)
                    || !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number
                    || !size.TryGetInt32(out var bytes) || bytes < 0
                    || !Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidDataException("Invalid GitHub release asset.");
                }
            }
        }
        return serializer.Deserialize<Release[]>(body);
    }

    private static IEnumerable<(string Relation, Uri Target, int Page)> PageLinks(HttpResponseMessage response, Uri page)
    {
        var relations = new HashSet<string>();
        var headers = response.Headers.TryGetValues("Link", out var values) ? values : [];
        foreach (var link in headers.SelectMany(header => header.Split(',')))
        {
            var match = Regex.Match(link.Trim(), """\A<([^<>\s]+)>\s*;\s*rel\s*=\s*(?<quote>"?)(?<rel>next|prev|first|last)\k<quote>\z""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var relation = match.Groups["rel"].Value.ToLowerInvariant();
            if (!match.Success || !relations.Add(relation) || !Uri.TryCreate(page, match.Groups[1].Value, out var target)
                || target.Scheme != page.Scheme || target.Authority != page.Authority
                || target.UserInfo.Length != 0 || target.Fragment.Length != 0)
            {
                throw new InvalidDataException("Invalid GitHub pagination link.");
            }
            var query = HttpUtility.ParseQueryString(target.Query);
            var pageValue = query["page"] ?? (relation is "prev" or "first" ? "1" : null);
            if (!int.TryParse(pageValue, NumberStyles.None, CultureInfo.InvariantCulture, out var targetPage)
                || targetPage < 1 || query["per_page"] is not (null or "30")
                || query.AllKeys.Any(key => key is not ("page" or "per_page")))
            {
                throw new InvalidDataException("Invalid GitHub pagination link.");
            }
            yield return (relation, target, targetPage);
        }
    }
}
