using System.Net;
using System.Text;
using MezzoRecovery.Agent.Api;
using MezzoRecovery.Agent.TapeOperations;
using Xunit;

namespace MezzoRecovery.Agent.Tests.TapeOperations;

public sealed class AgentTokenCacheTests
{
    private static readonly Uri BaseUri = new("https://api.test/");

    [Fact]
    public async Task ManyUploadsShareOneTokenRequest()
    {
        var handler = new TokenHandler(expiresInSeconds: 3600);
        var cache = new AgentTokenCache(new AgentApiClient(new HttpClient(handler)), BaseUri, Guid.NewGuid(), "secret");

        var tokens = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => cache.GetAsync(CancellationToken.None)));

        Assert.All(tokens, t => Assert.Equal("token-1", t));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ATokenCloseToExpiryIsFetchedAgain()
    {
        var handler = new TokenHandler(expiresInSeconds: 30);
        var cache = new AgentTokenCache(new AgentApiClient(new HttpClient(handler)), BaseUri, Guid.NewGuid(), "secret");

        await cache.GetAsync(CancellationToken.None);
        var second = await cache.GetAsync(CancellationToken.None);

        Assert.Equal("token-2", second);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ARejectedRequestIsNotCached()
    {
        var handler = new TokenHandler(expiresInSeconds: 3600) { Status = HttpStatusCode.TooManyRequests };
        var cache = new AgentTokenCache(new AgentApiClient(new HttpClient(handler)), BaseUri, Guid.NewGuid(), "secret");

        Assert.Null(await cache.GetAsync(CancellationToken.None));
        handler.Status = HttpStatusCode.OK;
        Assert.Equal("token-2", await cache.GetAsync(CancellationToken.None));
    }

    private sealed class TokenHandler(int expiresInSeconds) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _calls);
            if (Status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(Status));

            var body = $$"""{"accessToken":"token-{{n}}","expiresInSeconds":{{expiresInSeconds}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
