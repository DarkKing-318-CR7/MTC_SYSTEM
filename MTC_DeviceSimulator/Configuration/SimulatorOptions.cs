using System;

namespace MTC_DeviceSimulator.Configuration;

public sealed class SimulatorOptions
{
    public string BaseUrl { get; set; } = "http://localhost:5006";
    public string DeviceCode { get; set; } = string.Empty;
    public string? Otp { get; set; }
    public string? QrToken { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public int HeartbeatSeconds { get; set; } = 20;
    public int Volume { get; set; } = 50;
    public double Latitude { get; set; } = 10.762622;
    public double Longitude { get; set; } = 106.660172;
    public string IpAddress { get; set; } = "127.0.0.1";
    public string InstallationAddress { get; set; } = "DEV4 Device Simulator";
    public string AppVersion { get; set; } = "dev4-simulator/1.0.0";
    public string PlayStatus { get; set; } = "Dừng phát bản tin";
    public long FreeStorageBytes { get; set; } = 1073741824; // 1 GB default

    // UI and Media Options
    public bool UiEnabled { get; set; } = true;
    public string UiUrl { get; set; } = "http://127.0.0.1:5100";
    public bool Headless { get; set; } = false;
    public bool AllowExternalMedia { get; set; } = false;
    public List<string> AllowedExternalHosts { get; set; } = new();

    public void Validate()
    {
        if (!string.IsNullOrWhiteSpace(Otp) && !string.IsNullOrWhiteSpace(QrToken))
        {
            throw new InvalidOperationException("Không thể cấu hình đồng thời cả OTP và QR Token.");
        }

        if (HeartbeatSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(HeartbeatSeconds), "Chu kỳ heartbeat phải lớn hơn 0 giây.");
        }

        if (Volume < 0 || Volume > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(Volume), "Âm lượng phải nằm trong khoảng 0 đến 100.");
        }
    }

    public static SimulatorOptions FromArgsAndEnvironment(string[] args)
    {
        var options = new SimulatorOptions();

        // 1. Load from environment variables first
        options.BaseUrl = GetEnv("MTC_SIM_BASE_URL", options.BaseUrl);
        options.DeviceCode = GetEnv("MTC_SIM_DEVICE_CODE", options.DeviceCode);
        options.Otp = GetEnvOrNull("MTC_SIM_OTP");
        options.QrToken = GetEnvOrNull("MTC_SIM_QR_TOKEN");
        options.AccessToken = GetEnvOrNull("MTC_SIM_ACCESS_TOKEN");
        options.RefreshToken = GetEnvOrNull("MTC_SIM_REFRESH_TOKEN");

        if (int.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_HEARTBEAT_SECONDS"), out var hbSec) && hbSec > 0)
            options.HeartbeatSeconds = hbSec;

        if (int.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_VOLUME"), out var vol) && vol >= 0 && vol <= 100)
            options.Volume = vol;

        if (double.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_LATITUDE"), out var lat))
            options.Latitude = lat;

        if (double.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_LONGITUDE"), out var lng))
            options.Longitude = lng;

        options.IpAddress = GetEnv("MTC_SIM_IP_ADDRESS", options.IpAddress);
        options.InstallationAddress = GetEnv("MTC_SIM_INSTALLATION_ADDRESS", options.InstallationAddress);
        options.AppVersion = GetEnv("MTC_SIM_APP_VERSION", options.AppVersion);

        if (bool.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_UI_ENABLED"), out var uiEn))
            options.UiEnabled = uiEn;
        options.UiUrl = GetEnv("MTC_SIM_UI_URL", options.UiUrl);
        if (bool.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_HEADLESS"), out var headless))
            options.Headless = headless;
        if (bool.TryParse(Environment.GetEnvironmentVariable("MTC_SIM_ALLOW_EXTERNAL_MEDIA"), out var allowExt))
            options.AllowExternalMedia = allowExt;

        var extHosts = Environment.GetEnvironmentVariable("MTC_SIM_ALLOWED_EXTERNAL_HOSTS");
        if (!string.IsNullOrWhiteSpace(extHosts))
        {
            options.AllowedExternalHosts = new List<string>(extHosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        // 2. Override with CLI args if specified (--param value or --param=value)
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--"))
            {
                string key;
                string? value = null;
                var eqIdx = arg.IndexOf('=');
                if (eqIdx > 0)
                {
                    key = arg.Substring(2, eqIdx - 2);
                    value = arg.Substring(eqIdx + 1);
                }
                else
                {
                    key = arg.Substring(2);
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                    {
                        value = args[++i];
                    }
                }

                if (value != null)
                {
                    switch (key.ToLowerInvariant())
                    {
                        case "base-url":
                        case "baseurl":
                            options.BaseUrl = value;
                            break;
                        case "device-code":
                        case "devicecode":
                            options.DeviceCode = value;
                            break;
                        case "otp":
                            options.Otp = value;
                            break;
                        case "qr-token":
                        case "qrtoken":
                            options.QrToken = value;
                            break;
                        case "access-token":
                        case "accesstoken":
                            options.AccessToken = value;
                            break;
                        case "refresh-token":
                        case "refreshtoken":
                            options.RefreshToken = value;
                            break;
                        case "heartbeat-seconds":
                        case "heartbeatseconds":
                            if (int.TryParse(value, out var parsedHb) && parsedHb > 0)
                                options.HeartbeatSeconds = parsedHb;
                            break;
                        case "volume":
                            if (int.TryParse(value, out var parsedVol) && parsedVol >= 0 && parsedVol <= 100)
                                options.Volume = parsedVol;
                            break;
                        case "lat":
                        case "latitude":
                            if (double.TryParse(value, out var parsedLat))
                                options.Latitude = parsedLat;
                            break;
                        case "lng":
                        case "longitude":
                            if (double.TryParse(value, out var parsedLng))
                                options.Longitude = parsedLng;
                            break;
                        case "ip":
                        case "ip-address":
                            options.IpAddress = value;
                            break;
                        case "app-version":
                            options.AppVersion = value;
                            break;
                        case "ui-enabled":
                            if (bool.TryParse(value, out var parsedUiEn))
                                options.UiEnabled = parsedUiEn;
                            break;
                        case "ui-url":
                            options.UiUrl = value;
                            break;
                        case "headless":
                            if (bool.TryParse(value, out var parsedHeadless))
                                options.Headless = parsedHeadless;
                            break;
                        case "allow-external-media":
                            if (bool.TryParse(value, out var parsedAllowExt))
                                options.AllowExternalMedia = parsedAllowExt;
                            break;
                    }
                }
            }
        }

        options.Validate();
        return options;
    }

    public static string MaskToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "(none)";
        if (token.Length <= 10) return "******";
        return $"{token[..6]}...{token[^4..]}";
    }

    private static string GetEnv(string name, string defaultValue)
    {
        var val = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(val) ? defaultValue : val.Trim();
    }

    private static string? GetEnvOrNull(string name)
    {
        var val = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
    }
}
