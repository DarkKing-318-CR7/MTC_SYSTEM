using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Contracts;

namespace MTC_DeviceSimulator.Services;

public sealed class DeviceAuthClient
{
    private readonly HttpClient _httpClient;
    private readonly SimulatorOptions _options;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public Guid? DeviceId { get; private set; }
    public string? AccessToken { get; private set; }
    public DateTimeOffset? AccessTokenExpiresAt { get; private set; }
    public string? RefreshToken { get; private set; }
    public DateTimeOffset? RefreshTokenExpiresAt { get; private set; }

    public DeviceAuthClient(HttpClient httpClient, SimulatorOptions options)
    {
        _httpClient = httpClient;
        _options = options;

        if (!string.IsNullOrWhiteSpace(options.RefreshToken))
        {
            RefreshToken = options.RefreshToken;
            RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(7);
        }

        if (!string.IsNullOrWhiteSpace(options.AccessToken))
        {
            AccessToken = options.AccessToken;
            AccessTokenExpiresAt = ExtractExpiration(AccessToken);
            DeviceId = ExtractDeviceId(AccessToken);

            if (AccessTokenExpiresAt == null)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[AUTH WARNING] Could not parse expiration ('exp') claim from provided AccessToken. " +
                    (string.IsNullOrWhiteSpace(options.RefreshToken)
                        ? "No RefreshToken provided; letting server validate token."
                        : "RefreshToken is available and will be used to refresh prior to connection."));
                Console.ResetColor();

                if (!string.IsNullOrWhiteSpace(options.RefreshToken))
                {
                    // Expired marker to trigger proactive refresh before connect
                    AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
                }
            }
            else
            {
                Console.WriteLine($"[AUTH] Provided AccessToken expires at: {AccessTokenExpiresAt:O}");
            }
        }
    }

    public void ClearSession()
    {
        AccessToken = null;
        RefreshToken = null;
        DeviceId = null;
        AccessTokenExpiresAt = null;
        RefreshTokenExpiresAt = null;
        _options.Otp = null;
        _options.QrToken = null;
        Console.WriteLine("[AUTH] Session credentials cleared from memory.");
    }

    public void InvalidateAccessTokenForTesting()
    {
        AccessToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJleHAiOjk5OTk5OTk5OTl9.invalid_signature_for_test";
        AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
        Console.WriteLine("[AUTH] AccessToken invalidated for testing 401 refresh-retry flow.");
    }

    public async Task<bool> ActivateWithCredentialsAsync(string deviceCode, string? otp, string? qrToken, string? baseUrl = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            _options.BaseUrl = baseUrl.TrimEnd('/');
            _httpClient.BaseAddress = new Uri(_options.BaseUrl);
        }

        _options.DeviceCode = deviceCode;
        _options.Otp = otp;
        _options.QrToken = qrToken;

        return await ActivateAsync(cancellationToken);
    }

    public async Task<bool> EnsureAuthenticatedAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(AccessToken))
        {
            // If access token is already expired and we have RefreshToken, refresh immediately!
            if (AccessTokenExpiresAt.HasValue && AccessTokenExpiresAt.Value <= DateTimeOffset.UtcNow && !string.IsNullOrWhiteSpace(RefreshToken))
            {
                Console.WriteLine("[AUTH] Provided AccessToken is already expired. Refreshing token prior to connecting...");
                return await RefreshAsync(cancellationToken);
            }
            return true;
        }

        if (!string.IsNullOrWhiteSpace(_options.Otp) || !string.IsNullOrWhiteSpace(_options.QrToken))
        {
            return await ActivateAsync(cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(RefreshToken))
        {
            return await RefreshAsync(cancellationToken);
        }

        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("[ERROR] Cannot authenticate: Missing AccessToken, RefreshToken, and OTP/QR token.");
        Console.ResetColor();
        return false;
    }

    public async Task<bool> ActivateAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            Console.WriteLine($"[AUTH] Activating device '{_options.DeviceCode}' via REST endpoint...");
            var request = new ActivateDeviceRequest
            {
                DeviceCode = _options.DeviceCode,
                Otp = _options.Otp,
                QrToken = _options.QrToken
            };

            var response = await _httpClient.PostAsJsonAsync("/api/device-auth/activate", request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[AUTH ERROR] Activation failed ({response.StatusCode}): {errorContent}");
                Console.ResetColor();
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<ApiResponse<DeviceTokenResponse>>(cancellationToken: cancellationToken);
            if (result == null || !result.Success || result.Data == null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[AUTH ERROR] Activation response invalid: {result?.Message ?? "No data"}");
                Console.ResetColor();
                return false;
            }

            DeviceId = result.Data.DeviceId;
            AccessToken = result.Data.AccessToken;
            AccessTokenExpiresAt = result.Data.AccessTokenExpiresAt;
            RefreshToken = result.Data.RefreshToken;
            RefreshTokenExpiresAt = result.Data.RefreshTokenExpiresAt;

            // Security: Clear OTP / QR tokens immediately after successful activation
            _options.Otp = null;
            _options.QrToken = null;

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[AUTH SUCCESS] Device activated! DeviceId: {DeviceId}, AccessToken: {SimulatorOptions.MaskToken(AccessToken)}, ExpiresAt: {AccessTokenExpiresAt:O}");
            Console.ResetColor();
            return true;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[AUTH EXCEPTION] Activation error: {ex.Message}");
            Console.ResetColor();
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(RefreshToken))
        {
            Console.WriteLine("[AUTH] No RefreshToken available to refresh access token.");
            return false;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            Console.WriteLine($"[AUTH] Refreshing device token for '{_options.DeviceCode}'...");
            var request = new RefreshDeviceTokenRequest
            {
                DeviceCode = _options.DeviceCode,
                RefreshToken = RefreshToken
            };

            var response = await _httpClient.PostAsJsonAsync("/api/device-auth/refresh", request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[AUTH ERROR] Token refresh failed ({response.StatusCode}): {errorContent}");
                Console.ResetColor();
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<ApiResponse<DeviceTokenResponse>>(cancellationToken: cancellationToken);
            if (result == null || !result.Success || result.Data == null)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[AUTH ERROR] Token refresh response invalid: {result?.Message ?? "No data"}");
                Console.ResetColor();
                return false;
            }

            DeviceId = result.Data.DeviceId;
            AccessToken = result.Data.AccessToken;
            AccessTokenExpiresAt = result.Data.AccessTokenExpiresAt;
            RefreshToken = result.Data.RefreshToken;
            RefreshTokenExpiresAt = result.Data.RefreshTokenExpiresAt;

            // Security: Clear OTP / QR tokens immediately after successful activation
            _options.Otp = null;
            _options.QrToken = null;

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[AUTH SUCCESS] Token refreshed! New AccessToken: {SimulatorOptions.MaskToken(AccessToken)}, ExpiresAt: {AccessTokenExpiresAt:O}");
            Console.ResetColor();
            return true;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[AUTH EXCEPTION] Token refresh error: {ex.Message}");
            Console.ResetColor();
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> GetValidAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        // If token expires within 60 seconds, attempt proactive refresh
        if (AccessTokenExpiresAt.HasValue &&
            AccessTokenExpiresAt.Value <= DateTimeOffset.UtcNow.AddSeconds(60) &&
            !string.IsNullOrWhiteSpace(RefreshToken))
        {
            Console.WriteLine("[AUTH] Access token is expiring soon, proactively refreshing...");
            var refreshed = await RefreshAsync(cancellationToken);
            if (!refreshed)
            {
                Console.WriteLine("[AUTH WARNING] Proactive refresh failed, falling back to current token.");
            }
        }

        return AccessToken;
    }

    public static DateTimeOffset? ExtractExpiration(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;

        try
        {
            var payloadSegment = parts[1];
            var padded = payloadSegment.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }
            var bytes = Convert.FromBase64String(padded);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("exp", out var expProp))
            {
                long seconds = expProp.ValueKind == JsonValueKind.Number
                    ? expProp.GetInt64()
                    : long.Parse(expProp.GetString()!);
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
        }
        catch
        {
            // Malformed token or missing claim
        }
        return null;
    }

    public static Guid? ExtractDeviceId(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;

        try
        {
            var payloadSegment = parts[1];
            var padded = payloadSegment.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }
            var bytes = Convert.FromBase64String(padded);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("nameid", out var idProp) ||
                doc.RootElement.TryGetProperty("sub", out idProp))
            {
                if (Guid.TryParse(idProp.GetString(), out var id)) return id;
            }
        }
        catch
        {
            // Malformed token
        }
        return null;
    }
}
