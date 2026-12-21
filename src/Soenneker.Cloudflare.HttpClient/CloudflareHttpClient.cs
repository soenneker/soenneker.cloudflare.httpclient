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
using System.Security.Cryptography;
using Soenneker.Utils.HttpClientCache.Abstract;

namespace Soenneker.Cloudflare.HttpClient;

/// <inheritdoc cref="ICloudflareHttpClient" />
public sealed class CloudflareHttpClient : ICloudflareHttpClient
{

    private readonly IHttpClientCache _httpClientCache;
    private readonly string _apiKey;
    private readonly string _defaultClientId = Guid.NewGuid().ToString("N");
    private int _defaultTracked;
    private readonly bool _requestResponseLogging;
    private readonly ILogger<CloudflareHttpClient> _logger;
    private ConditionalWeakTable<string, string>? _lookups;
    private ConcurrentDictionary<string, byte>? _clientIds;

    private static readonly Uri _prodBaseUrl = new("https://api.cloudflare.com/client/v4/");

    public CloudflareHttpClient(IHttpClientCache httpClientCache, IConfiguration config,
        ILogger<CloudflareHttpClient> logger)
    {
        _httpClientCache = httpClientCache;
        _apiKey = config.GetStringStrict("Cloudflare:ApiKey");
        _requestResponseLogging = config.GetValue<bool>("Cloudflare:RequestResponseLogging");
        _logger = logger;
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
        if (ReferenceEquals(clientId, _defaultClientId))
        {
            if (Volatile.Read(ref _defaultTracked) == 0)
                Volatile.Write(ref _defaultTracked, 1);
        }
        else
        {
            var ids = LazyInitializer.EnsureInitialized(ref _clientIds, static () => new ConcurrentDictionary<string, byte>(4, 7));
            if (!ids.ContainsKey(clientId))
                ids.TryAdd(clientId, 0);
        }

        // No closure: state passed explicitly + static lambda
        return _httpClientCache.Get(clientId, (apiKey, logging: _requestResponseLogging, logger: _logger),
            static state => new HttpClientOptions
            {
                BaseAddress = _prodBaseUrl,
                DefaultRequestHeaders = new Dictionary<string, string>
                {
                    { "Authorization", "Bearer " + state.apiKey },
                },
                DelegatingHandlerFactories = state.logging
                    ?
                    [
                        CreateLoggingFactory(state.logger)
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
        return Untrack(clientId);
    }

    public bool RemoveSync(CancellationToken cancellationToken = default) => RemoveSync(_apiKey, cancellationToken);

    public bool RemoveSync(string apiKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string clientId = GetClientId(apiKey);
        _httpClientCache.RemoveSync(clientId);
        return Untrack(clientId);
    }

    private bool Untrack(string clientId) =>
        ReferenceEquals(clientId, _defaultClientId)
            ? Interlocked.Exchange(ref _defaultTracked, 0) != 0
            : Volatile.Read(ref _clientIds)?.TryRemove(clientId, out _) == true;

    private static Func<System.Net.Http.DelegatingHandler> CreateLoggingFactory(ILogger logger) =>
        () => new HttpClientLoggingHandler(logger, new HttpClientLoggingOptions
        {
            LogLevel = LogLevel.Debug,
            LogRequestBody = true,
            LogResponseBody = true,
            LogQueryString = true,
            RedactedHeaders = ["Authorization"]
        });

    public void Dispose()
    {
        if (Volatile.Read(ref _defaultTracked) != 0)
            _httpClientCache.RemoveSync(_defaultClientId);

        if (Volatile.Read(ref _clientIds) is not { } ids)
            return;

        foreach (string clientId in ids.Keys)
        {
            _httpClientCache.RemoveSync(clientId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _defaultTracked) != 0)
            await _httpClientCache.Remove(_defaultClientId);

        if (Volatile.Read(ref _clientIds) is not { } ids)
            return;

        foreach (string clientId in ids.Keys)
        {
            await _httpClientCache.Remove(clientId);
        }
    }

    private string GetClientId(string apiKey) =>
        string.Equals(apiKey, _apiKey, StringComparison.Ordinal)
            ? _defaultClientId
            : LazyInitializer.EnsureInitialized(ref _lookups, static () => new ConditionalWeakTable<string, string>())
                             .GetOrAdd(apiKey, static (key, provider) => provider.CreateClientId(key), this);

    private string CreateClientId(string apiKey)
    {
        const int encodedLength = (SHA256.HashSizeInBytes + 2) / 3 * 4;
        return string.Create(_defaultClientId.Length + 1 + encodedLength, (apiKey, _defaultClientId), static (destination, state) =>
        {
            state._defaultClientId.AsSpan().CopyTo(destination);
            destination[state._defaultClientId.Length] = ':';

            int count = Encoding.UTF8.GetByteCount(state.apiKey);
            Span<byte> bytes = count <= 512 ? stackalloc byte[count] : new byte[count];
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            try
            {
                Encoding.UTF8.GetBytes(state.apiKey, bytes);
                SHA256.HashData(bytes, hash);
                Convert.TryToBase64Chars(hash, destination[(state._defaultClientId.Length + 1)..], out _);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                CryptographicOperations.ZeroMemory(hash);
            }
        });
    }
}
