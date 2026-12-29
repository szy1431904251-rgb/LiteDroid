# Security Policy

## Supported Versions

| Version | Supported |
| ------- | --------- |
| 2.1.x   | Yes       |
| 2.0.x   | Security fixes on latest 2.x only |
| < 2.0   | No        |

## Reporting a Vulnerability

Please do **not** open public GitHub issues containing exploit details, credentials, or proof-of-concept payloads.

Report suspected vulnerabilities privately using **GitHub Security Advisories** (Repository → **Security** → **Report a vulnerability**). Include:

- Affected version (e.g., `v2.1.0`) and Windows version
- Steps to reproduce or relevant log excerpts (with personal paths/tokens redacted)
- Expected vs. actual behavior and potential impact

We aim to acknowledge reports within 7 days and release fixes in a timely manner.

## Security Model & Trust Boundaries

- **No telemetry**: The launcher runs locally and does not upload diagnostics, usage data, or installed app lists.
- **Explicit upstream license consent**: Before downloading third-party components, users must review and confirm agreement to upstream license terms (Eclipse Temurin OpenJDK 17 and Google Android SDK License Agreement).
- **Verified downloads**:
  - Eclipse Temurin OpenJDK 17 archives are resolved from the official Adoptium v3 assets API and verified against their published **SHA-256** checksum before extraction.
  - Google Android SDK `cmdline-tools` archives are resolved from Google's official `repository2-3.xml` manifest and verified against their published checksum (**SHA-256** / **SHA-1**) before extraction.
  - Partial downloads use `Range` resume only when guarded by a strong `ETag` or `Last-Modified` validator via `If-Range`.
  - Archive extraction enforces ZipSlip path-traversal checks.
- **Privileged driver installation (UAC)**: Installing the optional Google AEHD hypervisor driver requires explicit user confirmation showing the exact path, canonical containment checks under `LiteDroidData\sdk\extras\google\Android_Emulator_Hypervisor_Driver\silent_install.bat` (or legacy `AndroidEmulatorData\`), shell metacharacter rejection, and symlink/reparse-point rejection across parent directories.
- **Isolated process invocation**: External tools (`emulator.exe`, `adb.exe`, `emulator-check.exe`, `powershell`, `explorer.exe`) use structured `ProcessStartInfo.ArgumentList` where supported, and ADB commands bind to the launched instance via `-s emulator-<port>`.
- **Release integrity**: GitHub Release builds run tests, use SHA-pinned GitHub Actions with minimal permissions, and publish `SHA256SUMS.txt` alongside `LiteDroid.exe`.
