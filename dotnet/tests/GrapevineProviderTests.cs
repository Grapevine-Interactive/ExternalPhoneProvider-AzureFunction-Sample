using System.Net;
using System.Text;
using System.Text.Json;
using Epp.Otp.Providers;
using Xunit;

namespace Epp.Otp.Tests;

public class GrapevineProviderTests
{
    private const string Endpoint = "https://applink.provider.example/jsonapplink/v2/send/sms";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 17, 8, 30, 15, TimeSpan.Zero);

    private static GrapevineProvider Provider(FakeSecrets? secrets = null) =>
        new(secrets ?? new FakeSecrets(), () => FixedNow);

    private static OtpDelivery Delivery(string message = "Your code is 918273.") =>
        new("+27821234567", message, "sms", "message-id", "correlation-id", "en-ZA", Otp: "918273");

    private static ProviderCredentials Credentials() =>
        new("apiKey", Secret: "auth-code", Identity: "ZZZ022");

    [Fact]
    public async Task SmsRequestUsesAppLinkJsonShapeWithCredentialsInBody()
    {
        var handler = new CaptureHandler("{\"resultCode\":0,\"resultText\":\"Process Successful\"}");
        using var client = new HttpClient(handler);

        var result = await Provider().SendOtpAsync(
            "sms", Endpoint, Delivery(), Credentials(), new TestEnv(), client, 1500);

        Assert.Equal(Outcome.Continue, result.Outcome);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(Endpoint, handler.Url);
        Assert.Equal("application/json", handler.Accept);
        Assert.False(handler.HadAuthorizationHeader);
        Assert.Equal("application/json", handler.ContentType);

        var expected = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["affiliateCode"] = "ZZZ022",
            ["authenticationCode"] = "auth-code",
            ["submitDateTime"] = "2026-12-17T10:30:15", // UTC+2, South Africa
            ["messageType"] = "text",
            ["persistCustomData"] = "true",
            ["recipientList"] = new
            {
                recipient = new[] { new { msisdn = "27821234567", message = "Your code is 918273.", deleteMessage = "true" } },
            },
            ["customData"] = new Dictionary<string, string> { ["correlationId"] = "correlation-id" },
        });
        Assert.Equal(expected, handler.Body);
    }

    [Theory]
    [InlineData("Your code is 001234.")]
    [InlineData("  Your code is 000000.\nDo not share.  ")]
    public async Task OriginalEntraMessageIsSentExactlyIncludingLeadingZeros(string message)
    {
        var handler = new CaptureHandler("{\"resultCode\":0}");
        using var client = new HttpClient(handler);

        await Provider().SendOtpAsync(
            "sms", Endpoint, Delivery(message), Credentials(), new TestEnv(), client, 1500);

        using var body = JsonDocument.Parse(handler.Body!);
        var sent = body.RootElement.GetProperty("recipientList").GetProperty("recipient")[0].GetProperty("message").GetString();
        Assert.Equal(message, sent);
    }

    [Fact]
    public async Task OtpMessageContentIsNotStoredByAppLink()
    {
        var handler = new CaptureHandler("{\"resultCode\":0}");
        using var client = new HttpClient(handler);

        await Provider().SendOtpAsync(
            "sms", Endpoint, Delivery(), Credentials(), new TestEnv(), client, 1500);

        using var body = JsonDocument.Parse(handler.Body!);
        var recipient = body.RootElement.GetProperty("recipientList").GetProperty("recipient")[0];
        Assert.Equal("true", recipient.GetProperty("deleteMessage").GetString());
    }

    [Theory]
    [InlineData("+27821234567", "27821234567")]
    [InlineData("27821234567", "27821234567")]
    [InlineData(" +447700900123 ", "447700900123")]
    public void PhoneNumbersBecomeAppLinkMsisdns(string phone, string expected) =>
        Assert.Equal(expected, GrapevineProvider.ToMsisdn(phone));

    [Theory]
    [InlineData("{\"resultCode\":0,\"resultText\":\"Process Successful\"}", Outcome.Continue, true, null)]
    [InlineData("{\"resultCode\":\"0\"}", Outcome.Continue, true, null)]
    [InlineData("{\"resultCode\":1,\"resultText\":\"Invalid Authentication\"}", Outcome.Fail, true, "provider_rejected")]
    [InlineData("{\"resultCode\":2,\"resultText\":\"Data Format error\"}", Outcome.Fail, true, "provider_rejected")]
    [InlineData("{\"resultCode\":3,\"resultText\":\"General error\"}", Outcome.Fail, true, "provider_rejected")]
    [InlineData("{\"resultCode\":99}", Outcome.Fail, false, "unrecognized_provider_status")]
    [InlineData("{\"resultCode\":\"zero\"}", Outcome.Fail, false, "unrecognized_provider_status")]
    [InlineData("{\"resultCode\":null}", Outcome.Fail, false, "unrecognized_provider_status")]
    [InlineData("{}", Outcome.Fail, false, "unrecognized_provider_status")]
    [InlineData("null", Outcome.Fail, false, "unrecognized_provider_status")]
    public async Task ResultCodesMapToOutcomesAndFailClosed(
        string body, Outcome expected, bool recognized, string? failureReason)
    {
        using var response = Json(200, body);
        var result = await Provider().SendResponseAsync(response, default);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(recognized, result.StatusRecognized);
        Assert.Equal(failureReason, result.FailureReason);
        Assert.Null(result.ProviderMessageId);
    }

    [Theory]
    [InlineData("{\"resultCode\":1}")]
    [InlineData("{\"resultCode\":2}")]
    public async Task RejectedRequestsReachEntraAsProviderFailures(string body)
    {
        using var response = Json(200, body);
        var result = await Provider().SendResponseAsync(response, default);
        Assert.Equal(502, PhoneProviderBase.ToEndpointHttpStatus(result));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(406)]
    public async Task HttpFailureCannotBecomeSuccessFromResultCode(int status)
    {
        using var response = Json(status, "{\"resultCode\":0}");
        var result = await Provider().SendResponseAsync(response, default);

        Assert.Equal(Outcome.Fail, result.Outcome);
        Assert.Equal("provider_http_error", result.FailureReason);
    }

    [Fact]
    public async Task PlainTextResponseIsAnUnrecognizedFailure()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("Process Successful", Encoding.UTF8, "text/plain"),
        };
        var result = await Provider().SendResponseAsync(response, default);

        Assert.Equal(Outcome.Fail, result.Outcome);
        Assert.False(result.StatusRecognized);
        Assert.Equal(502, PhoneProviderBase.ToEndpointHttpStatus(result));
    }

    [Fact]
    public async Task VoiceIsRejectedWithoutCallingAppLink()
    {
        var handler = new CaptureHandler("{\"resultCode\":0}");
        using var client = new HttpClient(handler);

        var result = await Provider().SendOtpAsync(
            "voice", Endpoint, Delivery() with { Channel = "voice" }, Credentials(), new TestEnv(), client, 1500);

        Assert.Equal(0, handler.Calls);
        Assert.Equal(Outcome.Fail, result.Outcome);
        Assert.Equal("provider_channel_unsupported", result.FailureReason);
        Assert.Equal(400, PhoneProviderBase.ToEndpointHttpStatus(result));
    }

    [Fact]
    public async Task CredentialsComeFromTheTwoNamedKeyVaultSecrets()
    {
        var secrets = new FakeSecrets
        {
            Values =
            {
                ["grapevine-affiliate-code"] = " ZZZ022 ",
                ["grapevine-authentication-code"] = "auth-code",
            },
        };

        var credentials = await Provider(secrets).FetchCredentialsAsync(new AppConfig());

        Assert.Equal("apiKey", credentials.Mode);
        Assert.Equal("ZZZ022", credentials.Identity);
        Assert.Equal("auth-code", credentials.Secret);
        Assert.Equal(
            new[] { "grapevine-affiliate-code", "grapevine-authentication-code" },
            secrets.Requested.OrderBy(name => name));
    }

    [Theory]
    [InlineData("grapevine-affiliate-code")]
    [InlineData("grapevine-authentication-code")]
    public async Task MissingOrBlankSecretIsUnavailable(string blank)
    {
        var secrets = new FakeSecrets
        {
            Values =
            {
                ["grapevine-affiliate-code"] = "ZZZ022",
                ["grapevine-authentication-code"] = "auth-code",
                [blank] = "  ",
            },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Provider(secrets).FetchCredentialsAsync(new AppConfig()));
    }

    [Fact]
    public void ProviderIdentityMatchesTheSetupProfile()
    {
        var provider = Provider();
        Assert.Equal("grapevine", provider.Name);
        Assert.Equal("apiKey", provider.AuthenticationMode);
    }

    private static HttpResponseMessage Json(int status, string body) =>
        new((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    internal sealed class FakeSecrets : ISecretResolver
    {
        public Dictionary<string, string> Values { get; } = new()
        {
            ["grapevine-affiliate-code"] = "ZZZ022",
            ["grapevine-authentication-code"] = "auth-code",
        };

        public List<string> Requested { get; } = [];

        public Task<string> ResolveAsync(string? secretName, CancellationToken cancellationToken = default)
        {
            lock (Requested) Requested.Add(secretName ?? string.Empty);
            return Task.FromResult(Values.TryGetValue(secretName ?? string.Empty, out var value) ? value : string.Empty);
        }
    }

    private sealed class CaptureHandler(string responseBody) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Url { get; private set; }
        public string? Accept { get; private set; }
        public bool HadAuthorizationHeader { get; private set; }
        public string? ContentType { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method;
            Url = request.RequestUri?.AbsoluteUri;
            Accept = request.Headers.Accept.SingleOrDefault()?.MediaType;
            HadAuthorizationHeader = request.Headers.Authorization is not null;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }
}
