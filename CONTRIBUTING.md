# Contributing to Kitecue

Start with a small, reproducible Windows task. For a new capability, describe the spoken request, what should change on screen and how Kitecue can verify it. For bugs, include the version, Windows build, input mode, expected outcome and a minimal example using dummy data.

## Local checks

1. Fork the repository and create a branch from main. Follow the [build instructions](README.md#build-from-source).
2. Keep the change focused. Add an offline regression test for the behavior you changed. Mock provider calls and use disposable documents or windows.
3. Run `./scripts/test.ps1` in PowerShell on Windows. For a UI change, also check high DPI, keyboard access and emergency stop.
4. In the pull request, state what you tested and what you could not verify. For a visible change include a cropped screenshot with sample content only.

Keep API keys, local settings, account IDs, recordings, screen captures of personal windows and generated binaries out of Git. Never run paid tests or manipulate real documents as part of the default test suite. See [security reporting](SECURITY.md) for sensitive issues.

Contributions are accepted under [Apache 2.0](LICENSE). Preserve applicable notices and document new dependencies and their licenses.
