using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Epp.Otp.Providers;

// Grapevine SMS AppLink (JSON) adapter. SMS only: Grapevine does not offer a voice channel here.
// AppLink authenticates with an affiliate code and authentication code carried in the request
// body, so this provider uses API-key mode with both values held in the customer's Key Vault.
public sealed class GrapevineProvider : PhoneProviderBase
{
    // Key Vault secret names. They must match deployment.authentication in setup/providers/grapevine.json.
    internal const string AffiliateCodeSecretName = "grapevine-affiliate-code";
    internal const string AuthenticationCodeSecretName = "grapevine-authentication-code";

    // AppLink examples use South African local time for submitDateTime. South Africa has no DST.
    private static readonly TimeSpan SouthAfricaOffset = TimeSpan.FromHours(2);

    private readonly ISecretResolver _secrets;
    private readonly Func<DateTimeOffset> _now;

    public GrapevineProvider(ISecretResolver secrets)
        : this(secrets, () => DateTimeOffset.UtcNow)
    {
    }

    internal GrapevineProvider(ISecretResolver secrets, Func<DateTimeOffset> now)
    {
        _secrets = secrets;
        _now = now;
    }

    public override string Name => "grapevine";
    public override string AuthenticationMode => "apiKey";

    public override async Task<ProviderCredentials> FetchCredentialsAsync(
        AppConfig config, CancellationToken cancellationToken = default)
    {
        var affiliate = _secrets.ResolveAsync(AffiliateCodeSecretName, cancellationToken);
        var authentication = _secrets.ResolveAsync(AuthenticationCodeSecretName, cancellationToken);
        await Task.WhenAll(affiliate, authentication).ConfigureAwait(false);

        var affiliateCode = affiliate.Result?.Trim();
        var authenticationCode = authentication.Result?.Trim();
        if (string.IsNullOrEmpty(affiliateCode) || string.IsNullOrEmpty(authenticationCode))
            throw new InvalidOperationException("provider credential unavailable");

        return new ProviderCredentials("apiKey", Secret: authenticationCode, Identity: affiliateCode);
    }

    public override Task<ProviderResult> SendOtpAsync(
        string channel, string endpoint, OtpDelivery delivery, ProviderCredentials credentials,
        IEnv env, HttpClient client, int timeoutMs, ILogger? logger = null)
    {
        // Fail without calling AppLink. Customers must not enable the Voice policy for this provider.
        if (channel != "sms")
            return Task.FromResult(new ProviderResult(Outcome.Fail, true, 400, ProviderStatusName: "UNSUPPORTED_CHANNEL")
            {
                FailureReason = "provider_channel_unsupported",
            });

        return SendJsonAsync<ResponseBody>(
            () => CreateRequest(endpoint, delivery, credentials),
            MapResponse,
            client,
            timeoutMs,
            logger);
    }

    private HttpRequestMessage CreateRequest(string endpoint, OtpDelivery delivery, ProviderCredentials credentials)
    {
        if (string.IsNullOrEmpty(credentials.Identity) || string.IsNullOrEmpty(credentials.Secret))
            throw new InvalidOperationException("provider credential unavailable");

        // deleteMessage (AppLink JSON 3.0.1+, per recipient) stops Grapevine storing the OTP message
        // content with the rest of the message data used for reporting.
        var body = new Request(
            credentials.Identity,
            credentials.Secret,
            _now().ToOffset(SouthAfricaOffset).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            "text",
            "true",
            new RecipientList([new Recipient(ToMsisdn(delivery.PhoneNumber), delivery.Message ?? string.Empty, "true")]),
            new Dictionary<string, string>
            {
                ["correlationId"] = delivery.CorrelationId ?? delivery.MessageId,
            });

        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    // Microsoft Entra ID sends E.164 (+27...). AppLink expects the international number without '+'.
    internal static string ToMsisdn(string phoneNumber) => phoneNumber.Trim().TrimStart('+');

    private static ProviderResult MapResponse(ResponseBody? body, HttpStatusCode httpStatus)
    {
        var code = body?.ResultCode?.Value;
        var (outcome, recognized) = code switch
        {
            "0" => (Outcome.Continue, true),          // Process Successful
            "1" => (Outcome.Fail, true),              // Invalid authentication
            "2" => (Outcome.Fail, true),              // Data format error
            "3" => (Outcome.Fail, true),              // General error
            _ => (Outcome.Fail, false),
        };
        var finalOutcome = (int)httpStatus is >= 200 and < 300 ? outcome : Outcome.Fail;
        return new ProviderResult(
            finalOutcome,
            recognized,
            (int)httpStatus,
            ProviderMessageId: null,
            ProviderStatusName: null,
            ProviderStatusCode: code ?? "UNKNOWN",
            ProviderStatusDescription: body?.ResultText)
        {
            FailureReason = ClassifyFailure(httpStatus, finalOutcome, recognized),
        };
    }

    private sealed record Request(
        [property: JsonPropertyName("affiliateCode")] string AffiliateCode,
        [property: JsonPropertyName("authenticationCode")] string AuthenticationCode,
        [property: JsonPropertyName("submitDateTime")] string SubmitDateTime,
        [property: JsonPropertyName("messageType")] string MessageType,
        [property: JsonPropertyName("persistCustomData")] string PersistCustomData,
        [property: JsonPropertyName("recipientList")] RecipientList RecipientList,
        [property: JsonPropertyName("customData")] IReadOnlyDictionary<string, string> CustomData)
    {
        public override string ToString() => nameof(Request);
    }

    private sealed record RecipientList(
        [property: JsonPropertyName("recipient")] IReadOnlyList<Recipient> Recipient);

    private sealed record Recipient(
        [property: JsonPropertyName("msisdn")] string Msisdn,
        [property: JsonPropertyName("message")] string Message,
        [property: JsonPropertyName("deleteMessage")] string DeleteMessage)
    {
        public override string ToString() => nameof(Recipient);
    }

    private sealed record ResponseBody(
        [property: JsonPropertyName("resultCode")] ResultCode? ResultCode,
        [property: JsonPropertyName("resultText")] string? ResultText);

    // AppLink documents resultCode as a number; accept a numeric string too.
    [JsonConverter(typeof(ResultCodeConverter))]
    private sealed record ResultCode(string? Value);

    private sealed class ResultCodeConverter : JsonConverter<ResultCode>
    {
        public override ResultCode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number))
                return new ResultCode(number.ToString(CultureInfo.InvariantCulture));
            if (reader.TokenType == JsonTokenType.String
                && long.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return new ResultCode(parsed.ToString(CultureInfo.InvariantCulture));
            reader.Skip();
            return new ResultCode(null);
        }

        public override void Write(Utf8JsonWriter writer, ResultCode value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}
