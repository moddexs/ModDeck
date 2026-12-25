using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Web;

namespace ModdeckDesktop;

public sealed class ApiException : Exception
{
    public int StatusCode { get; }
    public string? Field { get; }
    public ApiException(string message, int statusCode, string? field = null) : base(message)
    {
        StatusCode = statusCode;
        Field = field;
    }
}

public sealed class EventStreamHandle : IDisposable
{
    public HttpResponseMessage Response { get; }
    public Stream Stream { get; }
    public EventStreamHandle(HttpResponseMessage response, Stream stream)
    {
        Response = response;
        Stream = stream;
    }
    public void Dispose()
    {
        Stream.Dispose();
        Response.Dispose();
    }
}

public sealed class ApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly CookieContainer _cookies = new();
    private readonly HttpClientHandler _handler;
    private readonly HttpClient _api;
    private readonly HttpClient _transfer;
    private static readonly string[] ValidSchemes = { Uri.UriSchemeHttp, Uri.UriSchemeHttps };

    public string BaseUrl { get; private set; } = AppInfo.DefaultServer + "/";
    public string DisplayUrl => BaseUrl.TrimEnd('/');

    public ApiClient(string? baseUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl) && TryNormalizeBaseUrl(baseUrl, out var normalized))
            BaseUrl = normalized;
        _handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };
        _api = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(30) };
        _api.DefaultRequestHeaders.UserAgent.ParseAdd($"ModdeckDesktop/{AppInfo.Version}");
        _transfer = new HttpClient(_handler) { Timeout = Timeout.InfiniteTimeSpan };
        _transfer.DefaultRequestHeaders.UserAgent.ParseAdd($"ModdeckDesktop/{AppInfo.Version}");
    }

    public bool SetBaseUrl(string? input)
    {
        if (!TryNormalizeBaseUrl(input, out var normalized)) return false;
        if (BaseUrl != normalized)
        {
            BaseUrl = normalized;
            try
            {
                foreach (Cookie cookie in _cookies.GetAllCookies()) cookie.Expired = true;
            }
            catch
            {
                // Stale cookies are scoped per host; a server switch never needs them.
            }
        }
        return true;
    }

    public static bool TryNormalizeBaseUrl(string? input, out string normalized)
    {
        normalized = "";
        var text = (input ?? "").Trim();
        if (text.Length == 0) return false;
        if (!text.Contains("://")) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
        if (!ValidSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;
        var builder = new UriBuilder(uri) { Query = "", Fragment = "" };
        var path = builder.Path.TrimEnd('/');
        builder.Path = path + "/";
        normalized = builder.Uri.ToString();
        return true;
    }

    private Uri Url(string relative) => new(new Uri(BaseUrl), relative.TrimStart('/'));

    private static async Task<ApiException> BuildExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        string? message = null;
        string? field = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err)) message = err.GetString();
                if (doc.RootElement.TryGetProperty("field", out var fld)) field = fld.GetString();
            }
        }
        catch
        {
            // Fall through to a generic message.
        }
        message ??= status switch
        {
            400 => "The server rejected that request.",
            401 => "Please sign in first.",
            403 => "You do not have permission to do that.",
            404 => "That item could not be found on the server.",
            409 => "That already exists on the server.",
            413 => "That file is too large for this server.",
            429 => "Too many attempts. Please wait a moment and try again.",
            _ => $"The server returned an error ({status}).",
        };
        return new ApiException(message, status, field);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw await BuildExceptionAsync(response, ct).ConfigureAwait(false);
        var data = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
        if (data is null) throw new ApiException("The server sent an empty response.", (int)response.StatusCode);
        return data;
    }

    private async Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string relative, object? payload, CancellationToken ct, bool useTransfer = false)
    {
        var client = useTransfer ? _transfer : _api;
        using var request = new HttpRequestMessage(method, Url(relative));
        if (payload != null)
        {
            // Serialize explicitly so the request carries a Content-Length header.
            // (JsonContent streams with chunked encoding, which the Moddeck server rejects.)
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /* ------------------------------- Auth ------------------------------- */

    public async Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        using var response = await _api.GetAsync(Url("api/health"), ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    public async Task<UserInfo?> GetMeAsync(CancellationToken ct = default)
    {
        using var response = await _api.GetAsync(Url("api/auth/me"), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        var data = await ReadJsonAsync<UserResponse>(response, ct).ConfigureAwait(false);
        return data.User;
    }

    public async Task<UserInfo> LoginAsync(string identifier, string password, CancellationToken ct = default)
    {
        using var response = await SendJsonAsync(HttpMethod.Post, "api/auth/login", new { identifier, password }, ct).ConfigureAwait(false);
        var data = await ReadJsonAsync<AuthResponse>(response, ct).ConfigureAwait(false);
        return data.User ?? throw new ApiException("The server did not return your account.", 500);
    }

    public async Task<UserInfo> RegisterAsync(string username, string email, string password, CancellationToken ct = default)
    {
        using var response = await SendJsonAsync(HttpMethod.Post, "api/auth/register", new { username, email, password }, ct).ConfigureAwait(false);
        var data = await ReadJsonAsync<AuthResponse>(response, ct).ConfigureAwait(false);
        return data.User ?? throw new ApiException("The server did not return your account.", 500);
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        using var response = await SendJsonAsync(HttpMethod.Post, "api/auth/logout", new { }, ct).ConfigureAwait(false);
        // A failed logout should not trap the user in the app.
    }

    /* ------------------------------- Mods ------------------------------- */

    public async Task<ModsResponse> GetModsAsync(string? query = null, string? game = null, string sort = "new", bool mine = false, CancellationToken ct = default)
    {
        var qs = HttpUtility.ParseQueryString(string.Empty);
        if (!string.IsNullOrWhiteSpace(query)) qs["q"] = query.Trim();
        if (!string.IsNullOrWhiteSpace(game)) qs["game"] = game.Trim();
        qs["sort"] = string.IsNullOrWhiteSpace(sort) ? "new" : sort;
        if (mine) qs["mine"] = "1";
        using var response = await _api.GetAsync(Url("api/mods?" + qs), ct).ConfigureAwait(false);
        return await ReadJsonAsync<ModsResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task<StatsResponse> GetStatsAsync(CancellationToken ct = default)
    {
        using var response = await _api.GetAsync(Url("api/stats"), ct).ConfigureAwait(false);
        return await ReadJsonAsync<StatsResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task<AppInfoResponse> GetAppInfoAsync(CancellationToken ct = default)
    {
        using var response = await _api.GetAsync(Url("api/app-info"), ct).ConfigureAwait(false);
        return await ReadJsonAsync<AppInfoResponse>(response, ct).ConfigureAwait(false);
    }

    public async Task<ModItem> GetModAsync(string id, CancellationToken ct = default)
    {
        using var response = await _api.GetAsync(Url($"api/mods/{Uri.EscapeDataString(id)}"), ct).ConfigureAwait(false);
        var data = await ReadJsonAsync<ModResponse>(response, ct).ConfigureAwait(false);
        return data.Mod ?? throw new ApiException("That mod no longer exists.", 404);
    }

    public async Task DeleteModAsync(string id, CancellationToken ct = default)
    {
        using var response = await SendJsonAsync(HttpMethod.Delete, $"api/mods/{Uri.EscapeDataString(id)}", null, ct, useTransfer: true).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildExceptionAsync(response, ct).ConfigureAwait(false);
    }

    public async Task<ModItem> UploadModAsync(UploadForm form, IProgress<double>? progress, CancellationToken ct = default)
    {
        var qs = HttpUtility.ParseQueryString(string.Empty);
        qs["name"] = form.Name;
        qs["game"] = form.Game;
        qs["version"] = form.Version;
        qs["summary"] = form.Summary;
        if (!string.IsNullOrWhiteSpace(form.Description)) qs["description"] = form.Description;
        if (!string.IsNullOrWhiteSpace(form.Tags)) qs["tags"] = form.Tags;
        qs["filename"] = form.Filename;

        // The Moddeck API takes the raw file bytes as the request body, with all
        // metadata in the query string. Content-Length must be set explicitly so
        // the request is not sent with chunked transfer encoding.
        await using var fileStream = new FileStream(form.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        using var progressStream = new ProgressStream(fileStream, form.SizeBytes, progress);
        using var request = new HttpRequestMessage(HttpMethod.Post, Url("api/mods?" + qs));
        request.Content = new StreamContent(progressStream, 131072);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = form.SizeBytes;
        using var response = await _transfer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var data = await ReadJsonAsync<ModResponse>(response, ct).ConfigureAwait(false);
        return data.Mod ?? throw new ApiException("The server did not return the uploaded mod.", 500);
    }

    public async Task DownloadModAsync(ModItem mod, IProgress<double>? progress, CancellationToken ct = default)
    {
        using var response = await _transfer.GetAsync(Url($"api/mods/{Uri.EscapeDataString(mod.Id)}/download"),
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await BuildExceptionAsync(response, ct).ConfigureAwait(false);

        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Moddeck");
        Directory.CreateDirectory(folder);
        var safeName = string.Join("_", mod.Filename.Split(System.IO.Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "mod-file.bin";
        var destination = System.IO.Path.Combine(folder, safeName);
        var temp = destination + ".part";
        var total = response.Content.Headers.ContentLength ?? mod.SizeBytes;
        long received = 0;
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
            {
                var buffer = new byte[131072];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0) progress?.Report(Math.Clamp((double)received / total, 0, 1));
                }
            }
            File.Move(temp, destination, overwrite: true);
            progress?.Report(1);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    public async Task<EventStreamHandle> OpenEventStreamAsync(CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Url("api/events"));
        var response = await _transfer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var ex = await BuildExceptionAsync(response, ct).ConfigureAwait(false);
            response.Dispose();
            throw ex;
        }
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new EventStreamHandle(response, stream);
    }

    public void Dispose()
    {
        _api.Dispose();
        _transfer.Dispose();
        _handler.Dispose();
    }

    private sealed class ProgressStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _total;
        private readonly IProgress<double>? _progress;
        private long _read;

        public ProgressStream(Stream inner, long total, IProgress<double>? progress)
        {
            _inner = inner;
            _total = total;
            _progress = progress;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            Report(n);
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Report(n);
            return n;
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            Report(n);
            return n;
        }
        private void Report(int n)
        {
            if (n <= 0 || _total <= 0) return;
            _read += n;
            _progress?.Report(Math.Clamp((double)_read / _total, 0, 1));
        }
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
