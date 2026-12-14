using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Extensions.Configuration;
using Soenneker.Cloudflare.HttpClient.Abstract;
using Soenneker.Dtos.HttpClientOptions;
using Soenneker.HttpClients.LoggingHandler;
using Soenneker.Hashing.Sha256;
using Soenneker.Utils.HttpClientCache.Abstract;

namespace Soenneker.Cloudflare.HttpClient;

/// <inheritdoc cref="ICloudflareHttpClient" />
public sealed class CloudflareHttpClient : ICloudflareHttpClient
{
    private static readonly Sha256HashingUtil _sha256 = new();

    private readonly IHttpClientCache _httpClientCache;
    private readonly string _apiKey;
    private readonly string _defaultClientId;
    private readonly bool _requestResponseLogging;
    private readonly ILogger<CloudflareHttpClient> _logger;
    private readonly ConditionalWeakTable<string, string> _lookups = new();
    private readonly ConcurrentDictionary<string, byte> _clientIds = new();
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    private static readonly Uri _prodBaseUrl = new("https://api.cloudflare.com/client/v4/");

    public CloudflareHttpClient(IHttpClientCache httpClientCache, IConfiguration config,
        ILogger<CloudflareHttpClient> logger)
    {
        _httpClientCache = httpClientCache;
        _apiKey = config.GetStringStrict("Cloudflare:ApiKey");
        _requestResponseLogging = config.GetValue<bool>("Cloudflare:RequestResponseLogging");
        _logger = logger;
        _defaultClientId = CreateClientId(_apiKey);
    }

    public ValueTask<System.Net.Http.HttpClient> Get(CancellationToken cancellationToken = default)
    {
        return Get(_apiKey, cancellationToken);
    }

    public ValueTask<System.Net.Http.HttpClient> Get(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Cloudflare API key must be provided.", nameof(apiKey));

        string clientId = GetClientId(apiKey);
        _clientIds.TryAdd(clientId, 0);

        // No closure: state passed explicitly + static lambda
        return _httpClientCache.Get(clientId, (apiKey, logging: _requestResponseLogging, logger: _logger),
            static state => new HttpClientOptions
            {
                BaseAddress = _prodBaseUrl,
                DefaultRequestHeaders = new Dictionary<string, string>
                {
                    { "Authorization", $"Bearer {state.apiKey}" },
                },
                DelegatingHandlerFactories = state.logging
                    ?
                    [
                        () => new HttpClientLoggingHandler(state.logger, new HttpClientLoggingOptions
                        {
                            LogLevel = LogLevel.Debug,
                            LogRequestBody = true,
                            LogResponseBody = true,
                            LogQueryString = true,
                            RedactedHeaders = ["Authorization"]
                        })
                    ]
                    : null
            }, cancellationToken);
    }

    public ValueTask<bool> Remove(CancellationToken cancellationToken = default) => Remove(_apiKey, cancellationToken);

    public async ValueTask<bool> Remove(string apiKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string clientId = GetClientId(apiKey);
        await _httpClientCache.Remove(clientId);
        return _clientIds.TryRemove(clientId, out _);
    }

    public bool RemoveSync(CancellationToken cancellationToken = default) => RemoveSync(_apiKey, cancellationToken);

    public bool RemoveSync(string apiKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string clientId = GetClientId(apiKey);
        _httpClientCache.RemoveSync(clientId);
        return _clientIds.TryRemove(clientId, out _);
    }

    public void Dispose()
    {
        foreach (string clientId in _clientIds.Keys)
        {
            _httpClientCache.RemoveSync(clientId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string clientId in _clientIds.Keys)
        {
            await _httpClientCache.Remove(clientId);
        }
    }

    private string GetClientId(string apiKey) =>
        string.Equals(apiKey, _apiKey, StringComparison.Ordinal) ? _defaultClientId : _lookups.GetOrAdd(apiKey, static (key, provider) => provider.CreateClientId(key), this);

    private string CreateClientId(string apiKey)
    {
        byte[] hash = _sha256.Hash(Encoding.UTF8.GetBytes(apiKey));

        return $"{nameof(CloudflareHttpClient)}:{_instanceId}:{Convert.ToHexString(hash)}";
    }
}
