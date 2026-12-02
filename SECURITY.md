# Security Policy

## Reporting a Vulnerability

If you discover a security vulnerability, **please do not open a public GitHub issue**. Instead, report it privately so it can be fixed before details are public.

**Contact:** jcaxavier2@gmail.com

Please include as much of the following as you can:
- A description of the vulnerability and its potential impact
- Steps to reproduce it
- Any relevant logs, screenshots, or proof-of-concept code
- Which app version you tested on (Windows WPF / Linux Avalonia / Python backend / Updates & Community)

You should expect an initial response within a few days. Once the issue is confirmed, a fix will be prioritized and distributed through the affected platform’s official release channel. Credit will be given in the release notes or kept anonymous, your choice.

## Scope

Security reports may concern any of the following components:

- **Frontline** (C# / WPF) — Windows desktop overlay and official Store integration.
- **FrontLine-Linux** (C# / Avalonia) — Linux desktop overlay.
- **FrontlineServer** (Python) — system audio capture, song recognition, lyrics and translation, and local WebSocket communication between the interface and backend.
- **Updates & Community** — the read-only signed bulletin feed, its verifier, local cache and publishing process.

## Signed Updates & Community Feed (Windows 1.8.0)

The official Microsoft Store edition retrieves a public JSON bulletin from the project's GitHub Pages site over HTTPS. This is an informational feed, not an executable update mechanism.

- The verifier requires both Ed25519 and ML-DSA-65 signatures over the same domain-separated payload bytes. Both public keys are embedded in the application; keys supplied by the feed are not trusted.
- Missing or invalid signatures cause rejection. There is no single-signature fallback.
- The verifier checks the schema, product, channel, payload size, validity window, and feed ID. Previously accepted IDs and payload hashes are used to help prevent rollback and conflicting content.
- The feed is read-only; external links in the signed content are disabled by the verifier. No executable instructions are accepted from the feed.
- Private signing keys are kept outside the public repository and are not distributed with the app. Publication uses the maintainer's separate local signing workflow and pull requests to the protected branch.

Please report suspected signature bypasses, rollback attacks, unauthorized publications, key exposure, or unsafe content handling privately. Include the affected version and, if safe, the feed ID and a reproducible example. Do not send private keys, access tokens or other credentials.

## Privacy and Diagnostics

Song recognition uses short system-audio samples and sends audio-derived recognition data to an external recognition service. Optional usage statistics are separate and can be disabled in Settings → General. In supported Windows builds, these include the Updates & Community visibility preference and screen-opening events. The community feed can also be disabled independently.

See [PRIVACY.md](./PRIVACY.md) for the data categories, external services and controls. Please redact personal information, credentials and unrelated audio or lyrics from security reports.
