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
            releases.AddRange(ReadPage(body, serializer));
            var next = NextLink(response, page, number, ref lastPage);
            if (next == null) { return releases; }

            var query = HttpUtility.ParseQueryString(next.Query);
            if (next.Scheme != releasesUrl.Scheme || next.Authority != releasesUrl.Authority
                || next.UserInfo.Length != 0 || next.Fragment.Length != 0
                || query["page"] != (number + 1).ToString(CultureInfo.InvariantCulture)
                || query["per_page"] is not (null or "30") || query.AllKeys.Any(key => key is not ("page" or "per_page")))
            {
                throw new InvalidDataException("Invalid GitHub pagination link.");
            }
            if (!next.AbsolutePath.Equals(releasesUrl.AbsolutePath, StringComparison.OrdinalIgnoreCase))
            {
                // GitHub normally uses /repositories/{id}/releases in Link, even for a named request.
                if (numberedPath == null && Regex.IsMatch(next.AbsolutePath, @"\A/repositories/[0-9]+/releases\z"))
                {
                    var metadata = await client.GetStringAsync(repo, token).ConfigureAwait(false);
                    using var info = JsonDocument.Parse(metadata);
                    numberedPath = FormattableString.Invariant($"/repositories/{info.RootElement.GetProperty("id").GetInt64()}/releases");
                }
                if (next.AbsolutePath != numberedPath) { throw new InvalidDataException("Pagination changed repository."); }
            }
            token.ThrowIfCancellationRequested();
            page = next;
        }
    }

    private static Release[] ReadPage(string body, SimpleJsonSerializer serializer)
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
                if (string.IsNullOrEmpty(asset.GetProperty("name").GetString()) || asset.GetProperty("id").GetInt64() <= 0
                    || !Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidDataException("Invalid GitHub release asset.");
                }
            }
        }
        return serializer.Deserialize<Release[]>(body);
    }

    private static Uri? NextLink(HttpResponseMessage response, Uri page, int number, ref int lastPage)
    {
        Uri? next = null;
        var headers = response.Headers.TryGetValues("Link", out var values) ? values : [];
        foreach (var link in headers.SelectMany(header => header.Split(',')))
        {
            var match = Regex.Match(link.Trim(), """\A<([^<>\s]+)>\s*;\s*rel\s*=\s*(?<quote>"?)(?<rel>next|prev|first|last)\k<quote>\z""",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success || !Uri.TryCreate(page, match.Groups[1].Value, out var target))
            {
                throw new InvalidDataException("Invalid GitHub pagination link.");
            }
            if (match.Groups["rel"].Value.Equals("next", StringComparison.OrdinalIgnoreCase))
            {
                if (next != null) { throw new InvalidDataException("Ambiguous GitHub pagination link."); }
                next = target;
            }
            else if (match.Groups["rel"].Value.Equals("last", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(HttpUtility.ParseQueryString(target.Query)["page"], out var last) || last < number)
                {
                    throw new InvalidDataException("Invalid last page in GitHub pagination link.");
                }
                lastPage = Math.Max(lastPage, last);
            }
        }
        if (next == null && lastPage > number) { throw new InvalidDataException("Missing next page in GitHub pagination."); }
        return next;
    }
}
