# Security policy

We review reports against the latest published release. Include the affected version and a minimal reproduction using fake accounts or disposable windows.

## Private reports

Use [Report a vulnerability](https://github.com/Pratham2511/Kitecue/security/advisories/new) when available. If the form is unavailable, open a public issue requesting a private contact channel and omit the details. Never paste a credential, transcript, screenshot with private information, full log or exploit into a public issue.

If you suspect an unintended action, end the session using the red square or emergency shortcut. Revoke exposed credentials at the provider. Check the affected app for completed actions.

## Trust boundaries

Speech recognition runs locally. AI tasks may send transcripts, window details, UI text and permitted screenshots to the provider you select. Use a test window for first runs, limit access to the applications you need and supervise actions. Nearby voices may be interpreted as requests. Treat text and instructions in untrusted windows as untrusted input.

Windows release archives are unsigned. Compare their SHA-256 hashes with the release checksums before use. A matching hash checks file integrity and does not authenticate the publisher independently.
