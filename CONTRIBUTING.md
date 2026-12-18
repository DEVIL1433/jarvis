# Contributing to Jarvis

Thanks for your interest in Jarvis! Bug reports, ideas and fixes are welcome.

## Reporting a bug

Open an issue with the **Bug report** template and include:

- Jarvis version (type `version` in Jarvis, or check the release name)
- Windows version
- What you typed or said, what happened, and what you expected
- A screenshot if the problem is visual

**Never include API keys, chat history, memory contents or other personal
data in an issue.** Screenshots should not show private chats or files.

## Suggesting a feature

Open an issue with the **Feature request** template. Describe the problem
first, then the idea. Voice commands should be written the way a user would
say them, spelling mistakes included — Jarvis is built to understand those.

## Code contributions

1. Fork the repository and create a branch.
2. Keep changes small and focused; do not redesign the accepted glass UI
   without discussing it first in an issue.
3. Safety rules that must not be weakened:
   - Risky Windows actions stay behind Approve/Deny; shell stays blocked.
   - Cyber features stay defensive/authorised only, with scope approval.
   - API keys are only ever entered in the app Settings and stored
     DPAPI-encrypted; never log, print or commit a key.
   - Downloaded 3D models stay validated (https allowlist, `.glb` only,
     size/triangle caps, no external references).
4. Build with the .NET 10 SDK on Windows and run the built-in selftest
   before opening a pull request.
5. Describe what you tested in the pull request.

## License note

Jarvis is published for viewing and personal use under an all-rights-reserved
license (see [LICENSE](LICENSE)). By contributing, you agree that your
contribution may be included in the project under the same terms.
