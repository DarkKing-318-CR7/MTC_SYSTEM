using System;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using MTC_DeviceSimulator.Configuration;
using MTC_DeviceSimulator.Services;
using Xunit;

namespace MTC_System.Tests;

public class SimulatorUnitTests
{
    [Fact]
    public void SimulatorOptions_ThrowsWhenBothOtpAndQrTokenProvided()
    {
        var options = new SimulatorOptions
        {
            DeviceCode = "DEV-01",
            Otp = "123456",
            QrToken = "QR_TOKEN_STRING_12345"
        };

        var act = () => options.Validate();
        act.Should().Throw<InvalidOperationException>()
           .WithMessage("*đồng thời cả OTP và QR Token*");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void SimulatorOptions_ThrowsWhenHeartbeatSecondsInvalid(int invalidSeconds)
    {
        var options = new SimulatorOptions
        {
            DeviceCode = "DEV-01",
            HeartbeatSeconds = invalidSeconds
        };

        var act = () => options.Validate();
        act.Should().Throw<ArgumentOutOfRangeException>()
           .WithParameterName("HeartbeatSeconds");
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(105)]
    public void SimulatorOptions_ThrowsWhenVolumeOutOfRange(int invalidVolume)
    {
        var options = new SimulatorOptions
        {
            DeviceCode = "DEV-01",
            Volume = invalidVolume
        };

        var act = () => options.Validate();
        act.Should().Throw<ArgumentOutOfRangeException>()
           .WithParameterName("Volume");
    }

    [Fact]
    public void SimulatorOptions_ParsesCommandLineArgsCorrectly()
    {
        var args = new[]
        {
            "--base-url=http://testserver:5000",
            "--device-code", "SIM-TEST-99",
            "--heartbeat-seconds=30",
            "--volume=65",
            "--lat=10.5",
            "--lng=106.5",
            "--ip=10.0.0.1"
        };

        var options = SimulatorOptions.FromArgsAndEnvironment(args);

        options.BaseUrl.Should().Be("http://testserver:5000");
        options.DeviceCode.Should().Be("SIM-TEST-99");
        options.HeartbeatSeconds.Should().Be(30);
        options.Volume.Should().Be(65);
        options.Latitude.Should().Be(10.5);
        options.Longitude.Should().Be(106.5);
        options.IpAddress.Should().Be("10.0.0.1");
    }

    [Theory]
    [InlineData(null, "(none)")]
    [InlineData("", "(none)")]
    [InlineData("   ", "(none)")]
    [InlineData("12345", "******")]
    [InlineData("1234567890", "******")]
    [InlineData("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.1234", "eyJhbG...1234")]
    public void MaskToken_MasksProperly_AndDoesNotExposeSecrets(string? input, string expected)
    {
        var masked = SimulatorOptions.MaskToken(input);
        masked.Should().Be(expected);
    }

    [Fact]
    public void DeviceAuthClient_ExtractExpiration_ParsesValidExp()
    {
        var expectedTime = DateTimeOffset.UtcNow.AddMinutes(15);
        var jwt = CreateDummyJwt(expectedTime.ToUnixTimeSeconds(), Guid.NewGuid());

        var extracted = DeviceAuthClient.ExtractExpiration(jwt);

        extracted.Should().NotBeNull();
        extracted!.Value.ToUnixTimeSeconds().Should().Be(expectedTime.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    [InlineData("header.notbase64.signature")]
    [InlineData("header.e30.signature")] // {} without exp claim
    public void DeviceAuthClient_ExtractExpiration_ReturnsNullForMalformedOrMissingExp(string? malformedJwt)
    {
        var extracted = DeviceAuthClient.ExtractExpiration(malformedJwt);
        extracted.Should().BeNull();
    }

    [Fact]
    public void DeviceAuthClient_ExtractExpiration_DetectsExpiredToken()
    {
        var pastTime = DateTimeOffset.UtcNow.AddHours(-2);
        var jwt = CreateDummyJwt(pastTime.ToUnixTimeSeconds(), Guid.NewGuid());

        var extracted = DeviceAuthClient.ExtractExpiration(jwt);

        extracted.Should().NotBeNull();
        extracted!.Value.Should().BeBefore(DateTimeOffset.UtcNow);
    }

    [Fact]
    public void DeviceAuthClient_ExtractDeviceId_ParsesValidSubOrNameid()
    {
        var expectedId = Guid.NewGuid();
        var jwt = CreateDummyJwt(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), expectedId);

        var extractedId = DeviceAuthClient.ExtractDeviceId(jwt);

        extractedId.Should().Be(expectedId);
    }

    private static string CreateDummyJwt(long expSeconds, Guid deviceId)
    {
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var payloadObj = new
        {
            exp = expSeconds,
            nameid = deviceId.ToString(),
            device_code = "SIM-DEV"
        };
        var payloadJson = JsonSerializer.Serialize(payloadObj);
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{header}.{payload}.dummysignature";
    }
}
