using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Contracts;
using MTC_DeviceSimulator.Models;
using MTC_DeviceSimulator.Services;
using Xunit;

namespace MTC_System.Tests;

public class PlayerAndProxyUnitTests
{
    [Fact]
    public void StartBroadcastCommandPayload_FromJson_ParsesCorrectly()
    {
        var broadcastId = Guid.NewGuid();
        var scheduleId = Guid.NewGuid();
        var mediaId = Guid.NewGuid();

        var json = $@"{{
            ""broadcastId"": ""{broadcastId}"",
            ""scheduleId"": ""{scheduleId}"",
            ""broadcastCode"": ""BRD-TEST-01"",
            ""broadcastName"": ""Bản tin thử nghiệm"",
            ""mediaId"": ""{mediaId}"",
            ""mediaType"": ""Video"",
            ""streamType"": ""HLS"",
            ""mediaUrl"": ""/api/media/{mediaId}/hls/index.m3u8"",
            ""durationSeconds"": 45,
            ""playMode"": ""Theo thứ tự""
        }}";

        using var doc = JsonDocument.Parse(json);
        var payload = StartBroadcastCommandPayload.FromJson(doc.RootElement);

        payload.Should().NotBeNull();
        payload!.BroadcastId.Should().Be(broadcastId);
        payload.ScheduleId.Should().Be(scheduleId);
        payload.BroadcastCode.Should().Be("BRD-TEST-01");
        payload.BroadcastName.Should().Be("Bản tin thử nghiệm");
        payload.MediaType.Should().Be("Video");
        payload.StreamType.Should().Be("HLS");
        payload.MediaUrl.Should().Be($"/api/media/{mediaId}/hls/index.m3u8");
        payload.DurationSeconds.Should().Be(45);
        payload.PlayMode.Should().Be("Theo thứ tự");
    }

    [Fact]
    public void StartBroadcastCommandPayload_WithPlaylistItems_ParsesAndOrdersCorrectly()
    {
        var json = @"{
            ""broadcastId"": ""99999999-9999-9999-9999-999999999999"",
            ""broadcastName"": ""Playlist Test"",
            ""playMode"": ""Lặp lại"",
            ""playlistItems"": [
                { ""mediaId"": ""11111111-1111-1111-1111-111111111111"", ""mediaName"": ""Item 2"", ""displayOrder"": 2, ""durationSeconds"": 10 },
                { ""mediaId"": ""22222222-2222-2222-2222-222222222222"", ""mediaName"": ""Item 1"", ""displayOrder"": 1, ""durationSeconds"": 20 }
            ]
        }";

        using var doc = JsonDocument.Parse(json);
        var payload = StartBroadcastCommandPayload.FromJson(doc.RootElement);

        payload.Should().NotBeNull();
        payload!.PlaylistItems.Should().HaveCount(2);

        var ordered = payload.PlaylistItems!.OrderBy(x => x.DisplayOrder).ToList();
        ordered[0].MediaName.Should().Be("Item 1");
        ordered[1].MediaName.Should().Be("Item 2");
    }

    [Theory]
    [InlineData("/api/media/123/hls/index.m3u8", "/media-proxy/api/media/123/hls/index.m3u8")]
    [InlineData("api/media/123/stream", "/media-proxy/api/media/123/stream")]
    [InlineData("http://example.com/stream.mp4", "/media-proxy/http://example.com/stream.mp4")]
    public void NormalizeToProxyUrl_NormalizesPathProperly(string input, string expected)
    {
        var result = PlaybackCoordinator.NormalizeToProxyUrl(input);
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("../secret.txt", true)]
    [InlineData("/api/media/../../../etc/passwd", true)]
    [InlineData("api/media/%2e%2e/test", true)]
    [InlineData("api/media/%2E%2E/test", true)]
    [InlineData("api/media/123/hls/segment_00001.ts", false)]
    [InlineData("api/media/456/stream", false)]
    public void ProtectedMediaProxy_DetectsPathTraversal(string path, bool expectedTraversal)
    {
        var isTraversal = ProtectedMediaProxy.IsPathTraversal(path);
        isTraversal.Should().Be(expectedTraversal);
    }

    [Theory]
    [InlineData("api/media/123/hls/index.m3u8", true)]
    [InlineData("/api/media/123/stream", true)]
    [InlineData("api/devices/123", false)]
    [InlineData("api/admin/login", false)]
    [InlineData("system/config", false)]
    public void ProtectedMediaProxy_ValidatesAllowedMediaPath(string path, bool expectedAllowed)
    {
        var isAllowed = ProtectedMediaProxy.IsAllowedMediaPath(path, out var cleanPath);
        isAllowed.Should().Be(expectedAllowed);
        if (expectedAllowed)
        {
            cleanPath.StartsWith("api/media", StringComparison.OrdinalIgnoreCase).Should().BeTrue();
        }
    }

    [Fact]
    public void ProtectedMediaProxy_RewritePlaylistIfNecessary_RewritesAbsoluteBackendUrls()
    {
        var backendUrl = "http://localhost:5006";
        var manifest = @"#EXTM3U
#EXT-X-VERSION:3
#EXT-X-TARGETDURATION:6
#EXTINF:6.000000,
http://localhost:5006/api/media/abc/hls/segment_00000.ts
#EXTINF:6.000000,
segment_00001.ts
#EXT-X-ENDLIST";

        var rewritten = ProtectedMediaProxy.RewritePlaylistIfNecessary(manifest, backendUrl);

        rewritten.Should().Contain("/media-proxy/api/media/abc/hls/segment_00000.ts");
        rewritten.Should().Contain("segment_00001.ts"); // Relative path is preserved
        rewritten.Should().NotContain("http://localhost:5006");
    }

    [Fact]
    public void SimulatorStateDto_DoesNotContainTokenStringsWhenSerialized()
    {
        var state = new SimulatorStateDto
        {
            DeviceCode = "DEV-TEST-01",
            DeviceId = Guid.NewGuid(),
            ConnectionStatus = "Đang kết nối",
            TokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
            Volume = 70,
            PlayStatus = "Đang phát bản tin",
            BackendUrl = "http://localhost:5006"
        };

        var json = JsonSerializer.Serialize(state);

        // Verify that sensitive tokens NEVER exist in the state DTO
        json.Should().NotContain("AccessToken");
        json.Should().NotContain("RefreshToken");
        json.Should().NotContain("accessToken");
        json.Should().NotContain("refreshToken");
        json.Should().NotContain("Bearer");
        json.Should().Contain("tokenExpiresAt"); // Only expiry timestamp is present
    }

    [Fact]
    public void SimulatorOptions_UiAndMediaOptions_HaveSafeDefaults()
    {
        var options = new SimulatorOptions();

        options.UiEnabled.Should().BeTrue();
        options.UiUrl.Should().Be("http://127.0.0.1:5100");
        options.Headless.Should().BeFalse();
        options.AllowExternalMedia.Should().BeFalse();
        options.AllowedExternalHosts.Should().BeEmpty();
    }
}
