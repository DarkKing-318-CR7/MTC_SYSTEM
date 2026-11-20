using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using MTC_DeviceSimulator.Configuration;

namespace MTC_DeviceSimulator.Services;

public sealed class ProtectedMediaProxy
{
    private readonly HttpClient _httpClient;
    private readonly DeviceAuthClient _authClient;
    private readonly SimulatorOptions _options;

    public ProtectedMediaProxy(HttpClient httpClient, DeviceAuthClient authClient, SimulatorOptions options)
    {
        _httpClient = httpClient;
        _authClient = authClient;
        _options = options;
    }

    public static bool IsPathTraversal(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Contains("..") ||
            path.Contains("%2e%2e", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("%2E%2E", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    public static bool IsAllowedMediaPath(string path, out string cleanPath)
    {
        cleanPath = (path ?? string.Empty).TrimStart('/');
        if (cleanPath.StartsWith("api/media/", StringComparison.OrdinalIgnoreCase) ||
            cleanPath.Equals("api/media", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    public async Task HandleProxyRequestAsync(HttpContext context, string backendPath, CancellationToken cancellationToken = default)
    {
        try
        {
            // 1. Validate Path Traversal
            if (IsPathTraversal(backendPath))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Path traversal is not allowed.", cancellationToken);
                return;
            }

        // 2. Validate Allowed Internal Path or External Media
        string targetUrl;
        bool isExternal = backendPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                          backendPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        if (isExternal)
        {
            if (!_options.AllowExternalMedia)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("External media streaming is disabled.", cancellationToken);
                return;
            }

            if (!Uri.TryCreate(backendPath, UriKind.Absolute, out var extUri))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Invalid external media URI.", cancellationToken);
                return;
            }

            if (!_options.AllowedExternalHosts.Contains(extUri.Host, StringComparer.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync($"External media host '{extUri.Host}' is not allowed.", cancellationToken);
                return;
            }

            targetUrl = backendPath;
        }
        else
        {
            if (!IsAllowedMediaPath(backendPath, out var cleanPath))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Access denied. Only /api/media paths are allowed through the media proxy.", cancellationToken);
                return;
            }

            targetUrl = $"{_options.BaseUrl.TrimEnd('/')}/{cleanPath}";
        }

        // 3. Obtain Device JWT
        var token = await _authClient.GetValidAccessTokenAsync(cancellationToken);

        // 4. Send request with Range and Authorization (with single 401 refresh retry)
        var response = await SendWithAuthAsync(targetUrl, token, context.Request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized && !isExternal)
        {
            // Token may have expired: attempt single refresh & single retry
            response.Dispose();
            var refreshed = await _authClient.RefreshAsync(cancellationToken);
            if (refreshed)
            {
                token = await _authClient.GetValidAccessTokenAsync(cancellationToken);
                response = await SendWithAuthAsync(targetUrl, token, context.Request, cancellationToken);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("Device authentication expired and refresh failed.", cancellationToken);
                return;
            }
        }

        using (response)
        {
            // 5. Forward status code
            context.Response.StatusCode = (int)response.StatusCode;

            // 6. Forward relevant response headers
            ForwardHeader(response.Content.Headers.ContentType?.ToString(), context.Response.Headers, "Content-Type");
            if (response.Content.Headers.ContentLength.HasValue)
            {
                context.Response.ContentLength = response.Content.Headers.ContentLength.Value;
            }
            ForwardHeader(response.Content.Headers.ContentRange?.ToString(), context.Response.Headers, "Content-Range");
            ForwardHeader(response.Headers.ETag?.ToString(), context.Response.Headers, "ETag");
            ForwardHeader(response.Headers.CacheControl?.ToString(), context.Response.Headers, "Cache-Control");

            foreach (var acceptRange in response.Headers.AcceptRanges)
            {
                context.Response.Headers["Accept-Ranges"] = acceptRange;
            }

            // 7. Stream response body
            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            bool isPlaylist = contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                             targetUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

            if (isPlaylist)
            {
                // For HLS playlists: stream text, ensure any absolute URLs inside manifest are rewritten if needed
                var manifestText = await response.Content.ReadAsStringAsync(cancellationToken);
                var rewritten = RewritePlaylistIfNecessary(manifestText, _options.BaseUrl);
                var bytes = Encoding.UTF8.GetBytes(rewritten);
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes, cancellationToken);
            }
            else
            {
                // Binary stream: direct copy with bounded memory
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await stream.CopyToAsync(context.Response.Body, cancellationToken);
            }
        }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[PROXY EXCEPTION] {ex}");
            Console.ResetColor();
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync($"Proxy Error: {ex.Message}", cancellationToken);
            }
        }
    }

    private async Task<HttpResponseMessage> SendWithAuthAsync(string url, string? token, HttpRequest sourceRequest, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);

        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        // Forward Range headers
        if (sourceRequest.Headers.TryGetValue("Range", out var rangeVal) && !string.IsNullOrWhiteSpace(rangeVal))
        {
            request.Headers.TryAddWithoutValidation("Range", rangeVal.ToString());
        }

        if (sourceRequest.Headers.TryGetValue("If-Range", out var ifRangeVal) && !string.IsNullOrWhiteSpace(ifRangeVal))
        {
            request.Headers.TryAddWithoutValidation("If-Range", ifRangeVal.ToString());
        }

        if (sourceRequest.Headers.TryGetValue("Accept", out var acceptVal) && !string.IsNullOrWhiteSpace(acceptVal))
        {
            request.Headers.TryAddWithoutValidation("Accept", acceptVal.ToString());
        }

        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    public static string RewritePlaylistIfNecessary(string manifestContent, string backendBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(manifestContent)) return string.Empty;

        var lines = manifestContent.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var sb = new StringBuilder();
        var normalizedBase = backendBaseUrl.TrimEnd('/');

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
            {
                // Absolute backend URL rewritten to local media proxy
                var path = line.Substring(normalizedBase.Length).TrimStart('/');
                sb.AppendLine($"/media-proxy/{path}");
            }
            else
            {
                sb.AppendLine(line);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static void ForwardHeader(string? value, IHeaderDictionary headers, string headerName)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            headers[headerName] = value;
        }
    }
}
