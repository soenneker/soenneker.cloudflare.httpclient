using System.Threading;
using System;
using System.Threading.Tasks;
using Soenneker.Cloudflare.HttpClient.Abstract;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.Cloudflare.HttpClient.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class CloudflareHttpClientTests : HostedUnitTest
{
    private readonly ICloudflareHttpClient _httpclient;

    public CloudflareHttpClientTests(Host host) : base(host)
    {
        _httpclient = Resolve<ICloudflareHttpClient>(true);
    }

    [Test]
    public async ValueTask Default_uses_configured_api_key(CancellationToken cancellationToken)
    {
        System.Net.Http.HttpClient client = await _httpclient.Get(cancellationToken: cancellationToken);

        string? authorization = client.DefaultRequestHeaders.Authorization?.ToString();

        if (authorization != "Bearer dummy-api-key")
            throw new InvalidOperationException($"Unexpected authorization header: {authorization}");
    }

    [Test]
    public async ValueTask Get_with_api_key_returns_keyed_clients(CancellationToken cancellationToken)
    {
        System.Net.Http.HttpClient first = await _httpclient.Get("first-api-key", cancellationToken: cancellationToken);
        System.Net.Http.HttpClient firstAgain = await _httpclient.Get("first-api-key", cancellationToken: cancellationToken);
        System.Net.Http.HttpClient second = await _httpclient.Get("second-api-key", cancellationToken: cancellationToken);

        if (!ReferenceEquals(first, firstAgain))
            throw new InvalidOperationException("Expected the same API key to reuse the cached Cloudflare HttpClient.");

        if (ReferenceEquals(first, second))
            throw new InvalidOperationException("Expected different API keys to use different Cloudflare HttpClient instances.");

        string? firstAuthorization = first.DefaultRequestHeaders.Authorization?.ToString();
        string? secondAuthorization = second.DefaultRequestHeaders.Authorization?.ToString();

        if (firstAuthorization != "Bearer first-api-key")
            throw new InvalidOperationException($"Unexpected first authorization header: {firstAuthorization}");

        if (secondAuthorization != "Bearer second-api-key")
            throw new InvalidOperationException($"Unexpected second authorization header: {secondAuthorization}");
    }

    [Test]
    public async ValueTask Removing_the_configured_key_leaves_alternate_clients_intact(CancellationToken cancellationToken)
    {
        using var cache = new Soenneker.Utils.HttpClientCache.HttpClientCache();
        var config = new Microsoft.Extensions.Configuration.ConfigurationManager();
        config["Cloudflare:ApiKey"] = "configured";
        using var provider = new CloudflareHttpClient(cache, config, Microsoft.Extensions.Logging.Abstractions.NullLogger<CloudflareHttpClient>.Instance);
        var original = await provider.Get(cancellationToken);
        var alternate = await provider.Get("alternate", cancellationToken);
        var copy = new string("configured".ToCharArray());
        if (!ReferenceEquals(original, await provider.Get(copy, cancellationToken)))
            throw new InvalidOperationException("Equivalent configured keys must share one client.");

        if (!await provider.Remove(copy, cancellationToken) || provider.RemoveSync(cancellationToken))
            throw new InvalidOperationException("A removal must be reported exactly once.");

        if (ReferenceEquals(original, await provider.Get(cancellationToken)) ||
            !ReferenceEquals(alternate, await provider.Get("alternate", cancellationToken)))
            throw new InvalidOperationException("Client removal affected the wrong cache entry.");
    }
}
