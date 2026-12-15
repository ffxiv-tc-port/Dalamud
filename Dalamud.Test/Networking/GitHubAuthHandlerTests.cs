#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Networking.Http;

using Xunit;

namespace Dalamud.Test.Networking
{
    public class GitHubAuthHandlerTests
    {
        private const string ApiAsset = "https://api.github.com/repos/ffxiv-tc-port/Foo/releases/assets/1";
        private const string RawFeed = "https://raw.githubusercontent.com/ffxiv-tc-port/DalamudPluginsTC/main/repo.json";

        private readonly List<(HttpStatusCode Status, string Host)> fallbacks = [];

        [Fact]
        public async Task ApiUnauthorizedIsRetriedOnceWithoutTheTokenKeepingRange()
        {
            var server = new Stub(r => r.Headers.Authorization is null ? HttpStatusCode.PartialContent : HttpStatusCode.Unauthorized);
            using var client = this.Client(server, "bad");

            var request = new HttpRequestMessage(HttpMethod.Get, ApiAsset);
            request.Headers.Range = new RangeHeaderValue(100, 199);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal(2, server.Seen.Count);
            Assert.Equal("Bearer bad", server.Seen[0].Authorization);
            Assert.Null(server.Seen[1].Authorization);
            Assert.All(server.Seen, s => Assert.Equal("bytes=100-199", s.Range));
            Assert.All(server.Seen, s => Assert.Contains("application/octet-stream", s.Accept));
            Assert.Equal([(HttpStatusCode.Unauthorized, "api.github.com")], this.fallbacks);
        }

        [Fact]
        public async Task RawNotFoundIsRetriedWithoutTheToken()
        {
            var server = new Stub(r => r.Headers.Authorization is null ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            using var client = this.Client(server, "bad");

            using var response = await client.GetAsync(RawFeed);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, server.Seen.Count);
            Assert.Single(this.fallbacks);
        }

        [Fact]
        public async Task AMissingRawFileIsNotReportedAsARejectedToken()
        {
            var server = new Stub(_ => HttpStatusCode.NotFound);
            using var client = this.Client(server, "good");

            using var response = await client.GetAsync(RawFeed);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(2, server.Seen.Count);
            Assert.Empty(this.fallbacks);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("0")]
        [InlineData("x")]
        public async Task AForbiddenThatMayBeTheRateLimitIsNotRetried(string? remaining)
        {
            var server = new Stub(_ => HttpStatusCode.Forbidden, remaining);
            using var client = this.Client(server, "token");

            using var response = await client.GetAsync(ApiAsset);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Single(server.Seen);
        }

        [Fact]
        public async Task AForbiddenWithRequestsLeftIsRetried()
        {
            var server = new Stub(r => r.Headers.Authorization is null ? HttpStatusCode.OK : HttpStatusCode.Forbidden, "4999");
            using var client = this.Client(server, "token");

            using var response = await client.GetAsync(ApiAsset);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, server.Seen.Count);
        }

        [Theory]
        [InlineData(RawFeed, HttpStatusCode.Unauthorized)]
        [InlineData(ApiAsset, HttpStatusCode.NotFound)]
        [InlineData("https://raw.githubusercontent.com/someone-else/repo/main/x.json", HttpStatusCode.NotFound)]
        public async Task OtherStatusesAndHostsAreSentOnce(string url, HttpStatusCode status)
        {
            var server = new Stub(_ => status);
            using var client = this.Client(server, "token");

            using var response = await client.GetAsync(url);

            Assert.Single(server.Seen);
        }

        [Fact]
        public async Task AValidTokenIsSentOnce()
        {
            var server = new Stub(_ => HttpStatusCode.OK);
            using var client = this.Client(server, "good");

            using var response = await client.GetAsync(ApiAsset);

            Assert.Single(server.Seen);
            Assert.Equal("Bearer good", server.Seen[0].Authorization);
        }

        [Fact]
        public async Task WithoutATokenNothingIsAttachedOrRetried()
        {
            var server = new Stub(_ => HttpStatusCode.NotFound);
            using var client = this.Client(server, null);

            using var response = await client.GetAsync(RawFeed);

            Assert.Single(server.Seen);
            Assert.Null(server.Seen[0].Authorization);
        }

        [Fact]
        public async Task RequestsWithABodyAreNotRetried()
        {
            var server = new Stub(_ => HttpStatusCode.Unauthorized);
            using var client = this.Client(server, "bad");

            using var response = await client.PostAsync(ApiAsset, new StringContent("x"));

            Assert.Single(server.Seen);
        }

        [Fact]
        public async Task ACallersOwnAuthorizationIsNotRetriedWithout()
        {
            var server = new Stub(_ => HttpStatusCode.Unauthorized);
            using var client = this.Client(server, "configured");

            var request = new HttpRequestMessage(HttpMethod.Get, ApiAsset);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "callers");
            using var response = await client.SendAsync(request);

            Assert.Single(server.Seen);
            Assert.Equal("Bearer callers", server.Seen[0].Authorization);
        }

        [Fact]
        public async Task TheTokenTestSeesTheRejection()
        {
            var server = new Stub(r => r.Headers.Authorization is null ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            using var client = new HttpClient(new GitHubAuthHandler(server, () => "bad", retryAnonymously: false));

            using var response = await client.GetAsync(ApiAsset);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Single(server.Seen);
        }

        private HttpClient Client(Stub server, string? token)
            => new(new GitHubAuthHandler(server, () => token, onAnonymousRetrySucceeded: (s, h) => this.fallbacks.Add((s, h))));

        private sealed class Stub(Func<HttpRequestMessage, HttpStatusCode> answer, string? rateLimitRemaining = null) : HttpMessageHandler
        {
            public List<(string? Authorization, string? Range, string Accept)> Seen { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                this.Seen.Add((request.Headers.Authorization?.ToString(), request.Headers.Range?.ToString(), request.Headers.Accept.ToString()));

                var response = new HttpResponseMessage(answer(request)) { RequestMessage = request };
                if (rateLimitRemaining is not null)
                    response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", rateLimitRemaining);

                return Task.FromResult(response);
            }
        }
    }
}
