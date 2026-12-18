# Grapevine AppLink provider (BYOT)

Sends Microsoft Entra ID SMS one-time passcodes through Grapevine SMS AppLink (JSON API).

| Item | Value |
| --- | --- |
| Provider ID | `grapevine` |
| Runtime | C# (`dotnet`) only |
| Channels | SMS only. Voice requests fail with HTTP 400 without calling AppLink. Don't enable the Voice policy. |
| Authentication | API key (`apiKey`). AppLink credentials travel in the request body. |
| Key Vault secrets | `grapevine-affiliate-code` (affiliate code), `grapevine-authentication-code` (authentication code) |
| Endpoint | `POST https://hp.vine.co.za/jsonapplink/v2/send/sms`, `Accept: application/json` |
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
  "recipientList": { "recipient": [ { "msisdn": "27821234567", "message": "<Entra message, unchanged>", "deleteMessage": "true" } ] },
  "customData": { "correlationId": "<Entra correlation ID>" }
}
```

`submitDateTime` is South African time (UTC+2). The MSISDN is the E.164 number without `+`.
`deleteMessage` (AppLink JSON 3.0.1+, set per recipient) stops Grapevine storing the message content, which contains the OTP.

## Test deployment (Grapevine tenant, 17 Dec 2026)

- Deployed from commit `74c8ae7` (direct ZIP) to South Africa North, Flex Consumption FC1, zero always-ready instances.
- SMS policy set to evaluation mode (`migrationPercentage` 100, `includeTargets` unchanged). An SMS MFA sign-in produced
  `POST api/SendOtp` → HTTP 200: Entra authentication, Easy Auth and decryption verified.
- That call took **2,370 ms**, almost all cold start (evaluation never calls AppLink). With AppLink added, a cold
  request would approach Entra's timeout.
- **Production requirement:** FC1 with at least one always-ready HTTP instance
  (`az functionapp scale config always-ready set ... --settings http=1`) or Premium EP1. Not optional.

## Open items before release

- [x] Production AppLink host confirmed: `hp.vine.co.za` (JSON, HTTPS). The XML AppLink endpoint is HTTP only, so XML is not used.
- [x] `deleteMessage` set per recipient (AppLink JSON 3.0.1, confirmed by Grapevine).
- [ ] **Go-live blocker:** `hp.vine.co.za/jsonapplink` reports version 2.0.12 and ignores `deleteMessage` (a test send on 17 Dec 2026 stored the message content). Grapevine must deploy AppLink JSON 3.0.1+ to production, then confirm a test send shows no content in the Messages report.
- [x] Production send verified 17 Dec 2026: `resultCode` 0 in 165 ms (from Johannesburg), SMS delivered with leading zeros intact.
- [ ] Measure AppLink latency from Azure South Africa North (p95 must stay well under the 2000 ms timeout). First single send from Johannesburg: 165 ms.
- [x] Repository moved to the Grapevine GitHub organization: `Grapevine-Interactive/ExternalPhoneProvider-AzureFunction-Sample` (18 Dec 2026).
