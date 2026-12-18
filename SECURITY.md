# Security Policy

## Supported versions

Only the latest release of Jarvis receives security fixes.

| Version | Supported |
| --- | --- |
| 3.4.x | ✅ |
| older | ❌ |

## Reporting a vulnerability

Please report security issues privately through GitHub:
open the repository's **Security** tab and choose
**“Report a vulnerability”** (private vulnerability reporting).

Please do **not** open a public issue for a security problem, and never
include API keys, tokens, chat history or personal data in a report.

## Security design notes

- API keys are entered only in the app Settings, stored DPAPI-encrypted
  on the PC, never logged and never included in backups or exports.
- Windows tool actions follow a policy: read-only and safe actions run
  directly, risky actions need explicit Approve/Deny, and shell/admin
  actions are always blocked. Every tool call is audit-logged.
- Cyber features are defensive and authorised-use only. Network checks
  beyond localhost require explicit scope approval naming the exact target.
- Downloaded 3D models come only from an https allowlist, are `.glb` only,
  size and triangle capped, validated, and refused if they reference
  external buffers or images.
- Dropped files are read for explanation only and are never executed.
  Screen capture requires approval every time and is never saved or shared.
- Sensitive replies such as generated passwords and decoded JWTs are never
  saved to chat history, spoken aloud or exported.
