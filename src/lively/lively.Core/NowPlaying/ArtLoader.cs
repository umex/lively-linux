namespace lively.Core.NowPlaying
{
    /// <summary>
    /// Loads the cover of an MPRIS track (<c>mpris:artUrl</c>) as base64, without a "data:" prefix. Only
    /// <c>file://</c>, <c>http://</c> and <c>https://</c> URLs are read, up to a size limit; anything else, or any
    /// failure, gives null. Results of HTTP URLs, null ones included, are kept in a small cache so the same cover is
    /// not fetched again on every change. Files are read every time: they are cheap, and players reuse a fixed path
    /// for changing covers.
    /// </summary>
    internal sealed class ArtLoader
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

        private readonly Func<Uri, CancellationToken, Task<(byte[] bytes, string? contentType)?>> fetch;
        private readonly int maxBytes;
        private readonly int cacheSize;

        private readonly object cacheLock = new();
        private readonly Dictionary<string, string?> cache = new(StringComparer.Ordinal);
        private readonly Queue<string> cacheOrder = new();

        /// <param name="fetch">Downloads a URL: the bytes and the Content-Type media type, or null on failure. Defaults to HTTP.</param>
        /// <param name="maxBytes">Larger covers are dropped (null).</param>
        /// <param name="cacheSize">How many URLs are remembered; the oldest is dropped first.</param>
        public ArtLoader(
            Func<Uri, CancellationToken, Task<(byte[] bytes, string? contentType)?>>? fetch = null,
            int maxBytes = 512 * 1024,
            int cacheSize = 16)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
            ArgumentOutOfRangeException.ThrowIfNegative(cacheSize);
            this.maxBytes = maxBytes;
            this.cacheSize = cacheSize;
            this.fetch = fetch ?? HttpFetchAsync;
        }

        /// <summary>How many URLs are cached, for tests.</summary>
        public int CacheCount
        {
            get
            {
                lock (cacheLock)
                {
                    return cache.Count;
                }
            }
        }

        /// <summary>The cover as base64, or null when there is none, it cannot be read, or it is too large.</summary>
        public async Task<string?> LoadAsync(string? artUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(artUrl)
                || !Uri.TryCreate(artUrl, UriKind.Absolute, out var uri)
                // On Linux a bare "/path" parses as an absolute file URI; only an explicit scheme counts.
                || !artUrl.StartsWith(uri.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            try
            {
                if (uri.Scheme == Uri.UriSchemeFile)
                {
                    return await LoadFileAsync(uri, ct).ConfigureAwait(false);
                }
                if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                {
                    return null;
                }
                lock (cacheLock)
                {
                    if (cache.TryGetValue(artUrl, out var cached))
                    {
                        return cached;
                    }
                }
                var result = await LoadHttpAsync(uri, ct).ConfigureAwait(false);
                Remember(artUrl, result);
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancelled by the caller: not a failure of the URL, so not cached.
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, $"Could not load cover art {artUrl}.");
                if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                {
                    Remember(artUrl, null);
                }
                return null;
            }
        }

        private async Task<string?> LoadFileAsync(Uri uri, CancellationToken ct)
        {
            if (uri.IsUnc)
            {
                return null;
            }
            var file = new FileInfo(uri.LocalPath);
            if (!file.Exists || file.Length > maxBytes)
            {
                return null;
            }
            var bytes = await File.ReadAllBytesAsync(file.FullName, ct).ConfigureAwait(false);
            return bytes.Length > maxBytes ? null : Convert.ToBase64String(bytes);
        }

        private async Task<string?> LoadHttpAsync(Uri uri, CancellationToken ct)
        {
            var response = await fetch(uri, ct).ConfigureAwait(false);
            if (response is not (byte[] bytes, var contentType) || bytes.Length > maxBytes || !IsImage(contentType))
            {
                return null;
            }
            return Convert.ToBase64String(bytes);
        }

        /// <summary>An <c>image/*</c> media type, or none at all.</summary>
        private static bool IsImage(string? contentType) =>
            contentType is null || contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

        private void Remember(string url, string? result)
        {
            if (cacheSize == 0)
            {
                return;
            }
            lock (cacheLock)
            {
                if (cache.ContainsKey(url))
                {
                    cache[url] = result;
                    return;
                }
                cache[url] = result;
                cacheOrder.Enqueue(url);
                while (cacheOrder.Count > cacheSize)
                {
                    cache.Remove(cacheOrder.Dequeue());
                }
            }
        }

        /// <summary>The default fetch: a GET that gives up (null) on an error status, a non-image type or more than maxBytes.</summary>
        private async Task<(byte[] bytes, string? contentType)?> HttpFetchAsync(Uri uri, CancellationToken ct)
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (!IsImage(contentType) || response.Content.Headers.ContentLength > maxBytes)
            {
                return null;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }
            return (buffer.ToArray(), contentType);
        }
    }
}
