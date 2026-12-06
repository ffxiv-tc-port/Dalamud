using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Utility.Internal;

namespace Dalamud.Networking.Http;

/// <summary>
/// A <see cref="DelegatingHandler"/> that attaches the configured GitHub token to requests aimed at
/// this organisation's GitHub hosts, and to no other request.
/// </summary>
/// <remarks>
/// The shared clients also talk to Universalis, kamori and other orgs' raw endpoints, so the token
/// must never be put in <see cref="HttpClient.DefaultRequestHeaders"/>.
/// The token is read once per request, so changing it in the settings takes effect without a restart.
/// .NET drops the Authorization header when following a redirect, so the signed storage URL that
/// GitHub's asset endpoint redirects to never sees it.
/// The organisation's repositories are public, so a GET/HEAD the token got rejected on is sent once more
/// without it. The token is still attached first: anonymous api.github.com calls are limited to 60 per hour per IP.
/// </remarks>
internal sealed class GitHubAuthHandler : DelegatingHandler
{
    /// <summary>
    /// The only GitHub owner whose URLs ever receive an Authorization header.
    /// </summary>
    public const string Owner = "ffxiv-tc-port";

    /// <summary>The <see cref="FeatureDisabledEcho"/> key of the fallback notice.</summary>
    internal const string EchoKey = "GitHubToken.Fallback";

    /// <summary>The chat line shown the first time an anonymous retry succeeds.</summary>
    internal const string FallbackChatLine =
        "Dalamud：GitHub 拒絕了設定裡的 GitHub 存取權杖，已改用不帶權杖的方式連線（插件庫列表、圖示與下載照常）。權杖可能已過期，可到 Dalamud 設定更新或清空。";

    private const string RawHost = "raw.githubusercontent.com";
    private const string ApiHost = "api.github.com";
    private const string ApiRepoPrefix = "/repos/" + Owner + "/";

    private static readonly ModuleLog Log = new("GITHUBAUTH");

    private static int fallbackReported;

    private readonly Func<string?> tokenProvider;
    private readonly bool retryAnonymously;
    private readonly Action<HttpStatusCode, string> onAnonymousRetrySucceeded;

    /// <summary>
    /// Initializes a new instance of the <see cref="GitHubAuthHandler"/> class.
    /// </summary>
    /// <param name="innerHandler">The handler that performs the request.</param>
    /// <param name="tokenProvider">
    /// Token source. Defaults to the Dalamud configuration; an explicit provider lets this handler be
    /// exercised outside a running service container.
    /// </param>
    /// <param name="retryAnonymously">
    /// Whether a request the token got rejected on is retried without it. The token test in the settings
    /// turns this off, since it has to see the rejection.
    /// </param>
    /// <param name="onAnonymousRetrySucceeded">
    /// Called with the rejected status and the host when an anonymous retry succeeds. Defaults to a chat
    /// notice and one Information line per session.
    /// </param>
    public GitHubAuthHandler(
        HttpMessageHandler innerHandler,
        Func<string?>? tokenProvider = null,
        bool retryAnonymously = true,
        Action<HttpStatusCode, string>? onAnonymousRetrySucceeded = null)
        : base(innerHandler)
    {
        this.tokenProvider = tokenProvider ?? GetConfiguredToken;
        this.retryAnonymously = retryAnonymously;
        this.onAnonymousRetrySucceeded = onAnonymousRetrySucceeded ?? ReportFallbackOnce;
    }

    /// <summary>
    /// Decides whether a URI is one of this organisation's GitHub endpoints.
    /// </summary>
    /// <param name="uri">The request URI. May be null or relative.</param>
    /// <returns>Whether an Authorization header may be attached to it.</returns>
    public static bool ShouldAuthenticate(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
            return false;

        return uri.Host switch
        {
            RawHost => FirstPathSegmentIsOwner(uri.AbsolutePath),
            ApiHost => uri.AbsolutePath.StartsWith(ApiRepoPrefix, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    /// <summary>
    /// Decides whether the response to a request that carried our token means GitHub rejected the token.
    /// </summary>
    /// <param name="request">The request that was sent with the token.</param>
    /// <param name="response">Its response.</param>
    /// <returns>Whether the same request may be sent again without the token.</returns>
    internal static bool IsTokenRejection(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (request.Content is not null || (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head))
            return false;

        // raw answers a rejected token with 404 and api with 401, even for public repositories.
        return request.RequestUri?.Host switch
        {
            RawHost => response.StatusCode == HttpStatusCode.NotFound,
            ApiHost => response.StatusCode == HttpStatusCode.Unauthorized ||
                       (response.StatusCode == HttpStatusCode.Forbidden && HasRateLimitLeft(response)),
            _ => false,
        };
    }

    /// <summary>
    /// Copies a body-less request with every header and option except Authorization, so a Range request stays one.
    /// </summary>
    /// <param name="request">The request to copy.</param>
    /// <returns>A request that has not been sent yet.</returns>
    internal static HttpRequestMessage CopyWithoutAuthorization(HttpRequestMessage request)
    {
        var copy = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };

        foreach (var header in request.Headers)
        {
            if (!string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        IDictionary<string, object?> options = copy.Options;
        foreach (var option in request.Options)
            options[option.Key] = option.Value;

        return copy;
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var attached = false;

        // An Authorization header the caller set itself always wins and is never retried without.
        if (request.Headers.Authorization is null && ShouldAuthenticate(request.RequestUri))
        {
            var token = this.tokenProvider();
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                attached = true;
            }
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!attached || !this.retryAnonymously || !IsTokenRejection(request, response))
            return response;

        var rejected = response.StatusCode;
        var retry = CopyWithoutAuthorization(request);
        response.Dispose();

        var anonymous = await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);

        // A raw 404 is also what a missing file returns; only a retry that worked shows the token was the problem.
        if (anonymous.IsSuccessStatusCode)
            this.onAnonymousRetrySucceeded(rejected, request.RequestUri!.Host);

        return anonymous;
    }

    // A 403 with requests left refuses the token. Without the header, or at 0, it may be the limit itself,
    // and an anonymous retry would only run into the lower anonymous limit.
    private static bool HasRateLimitLeft(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) &&
           int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var left) &&
           left > 0;

    private static void ReportFallbackOnce(HttpStatusCode rejected, string host)
    {
        if (Interlocked.Exchange(ref fallbackReported, 1) != 0)
            return;

        Log.Information(
            "GitHub rejected the configured token ({Status}) on {Host}; the request succeeded without it. Later fallbacks are not logged",
            (int)rejected,
            host);
        FeatureDisabledEcho.Report(EchoKey, FallbackChatLine);
    }

    // raw.githubusercontent.com/<owner>/<repo>/<ref>/<path> - only the first segment names the owner.
    private static bool FirstPathSegmentIsOwner(string absolutePath)
    {
        if (absolutePath.Length < 2 || absolutePath[0] != '/')
            return false;

        var end = absolutePath.IndexOf('/', 1);
        var length = (end < 0 ? absolutePath.Length : end) - 1;

        return length == Owner.Length &&
               string.Compare(absolutePath, 1, Owner, 0, length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static string? GetConfiguredToken()
        => Service<DalamudConfiguration>.GetNullable()?.GitHubToken;
}
