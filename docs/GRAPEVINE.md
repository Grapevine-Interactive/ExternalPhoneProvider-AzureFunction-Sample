# Grapevine AppLink provider (BYOT)

Sends Microsoft Entra ID SMS one-time passcodes through Grapevine SMS AppLink (JSON API).

| Item | Value |
| --- | --- |
| Provider ID | `grapevine` |
| Runtime | C# (`dotnet`) only |
| Channels | SMS only. Voice requests fail with HTTP 400 without calling AppLink. Don't enable the Voice policy. |
| Authentication | API key (`apiKey`). AppLink credentials travel in the request body. |
| Key Vault secrets | `grapevine-affiliate-code` (affiliate code), `grapevine-authentication-code` (authentication code) |
| Endpoint | `POST <applink-host>/jsonapplink/v2/send/sms`, `Accept: application/json` |
| Timeout | 2000 ms (profile `timeoutMilliseconds`) |

## Result mapping

| AppLink response | Outcome | Function returns |
| --- | --- | --- |
| HTTP 2xx and `resultCode` 0 | Accepted | 200 |
| HTTP 2xx and `resultCode` 1, 2 or 3 | Rejected | 502 |
| Any other `resultCode`, missing body, or non-JSON body | Unrecognized, fails closed | 502 |
| HTTP 4xx | Failed | 400 (429 stays 429) |
| HTTP 5xx | Failed | 502 |
| No response within the timeout | Timeout | 504 |

AppLink reports authentication and data errors as HTTP 200 with a non-zero `resultCode`, so the adapter
always reads the body and never treats a 2xx status alone as success.

## Request

```json
{
  "affiliateCode": "<from Key Vault>",
  "authenticationCode": "<from Key Vault>",
  "submitDateTime": "2026-12-17T10:30:15",
  "messageType": "text",
  "persistCustomData": "true",
  "recipientList": { "recipient": [ { "msisdn": "27821234567", "message": "<Entra message, unchanged>" } ] },
  "customData": { "correlationId": "<Entra correlation ID>" }
}
```

`submitDateTime` is South African time (UTC+2). The MSISDN is the E.164 number without `+`.

## Open items before release

- [ ] Confirm the production AppLink host name and the current send path (`/v2/send/sms` or `/202407v2/send/sms`), then update `setup/providers/grapevine.json`.
- [ ] Confirm how the JSON API carries `deleteMessage`, so OTP message content isn't stored on the Grapevine platform. Verify with `/send/echo`, then set it in `GrapevineProvider.CreateRequest`.
- [ ] Measure AppLink latency from Azure South Africa North (p95 must stay well under the 2000 ms timeout).
- [ ] Move this repository to the Grapevine GitHub organization before customer handover.
