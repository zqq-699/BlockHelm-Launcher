# BlockHelm Launcher Remote Update Manifests

This directory stores release notes and update manifest templates for
BlockHelm Launcher releases. The default branch does not store live
`latest.v2.json` or `latest.json` manifests.

The `update` directory is not used as the launcher's local runtime configuration.

## Channels

- `release/notes/`: stable release notes.
- `beta/notes/`: beta release notes.
- `latest.v2.template.json`: v2 manifest schema/template used by release and beta workflows.
- `latest.template.json`: legacy v1 manifest template retained for bridge releases (`PUBLISH_LEGACY_V1_MANIFEST=true` in `release.yml` / `beta.yml`) so `<= 0.11.2` clients can upgrade onto a v2-capable build before legacy `latest.json` manifests are frozen.

Live channel manifests are written by the release workflows to the
`update-manifests` branch in both GitHub and Gitee:

- `update/release/latest.v2.json`: stable release channel manifest (`schemaVersion: 2`).
- `update/beta/latest.v2.json`: beta channel manifest (`schemaVersion: 2`).
- `update/release/latest.json` / `update/beta/latest.json`: legacy v1 manifests published while `PUBLISH_LEGACY_V1_MANIFEST=true` is enabled for bridging `<= 0.11.2` clients, and frozen once bridge releases complete.

Update manifests are not signed. The workflows publish the exact same manifest
bytes to both providers and remove legacy `latest.json.sig` files from the
manifest branches. Historical release attachments and notes remain unchanged.

## Release Checklist

When preparing a new version, update the build metadata in
`Launcher.App/Launcher.App.csproj` and add a matching release notes file:

- Release notes:
  - `release/notes/{versionName}.md`, for example `release/notes/1.2.3.md`.
  - `beta/notes/{versionName}.md`, for example `beta/notes/1.2.3-beta.1.md`.
- `LauncherVersionCode` uses `MMmmppbb` semantics and is stored as a JSON number.
  - Release builds use `bb = 99`, for example `0.9.1` -> `90199`.
  - Beta builds use the beta revision for `bb`, for example `0.9.1-beta.1` -> `90101`.

Use `release-notes.template.md` as the starting point for every new release
note. Start with a level-one release title. The following level-two sections
are recommended when applicable, but names and ordering are not restricted:

- `新功能`
- `问题修复`
- `优化改进`
- `兼容性与迁移`
- `已知问题`
- `其他`

Beta notes may use English headings or introduce release-specific sections.
The dialog supports headings, paragraphs, ordered and unordered nested lists,
bold, italic, strikethrough, inline and fenced code, block quotes, horizontal
rules, and HTTP/HTTPS links. Raw HTML is displayed as text, image URLs are not
loaded, and tables are not enabled. Keep each notes file within 65536
characters. The release and beta workflows run
`scripts/validate-release-notes.ps1` before publishing.

The manifest carries the original Markdown in the `releaseNotes` string and
renders it directly in the update dialog.

The release workflows parse `versionName` from the Git tag and verify
`InformationalVersion`, `LauncherBuildChannel`, and `LauncherVersionCode` from
`Launcher.App/Launcher.App.csproj`. The workflows do not use live manifests to
decide the version being published.

## Manifest v2 Schema

After GitHub and Gitee Releases are created successfully, the workflow writes the
final remote manifest to `update/{channel}/latest.v2.json` on the
`update-manifests` branch in GitHub and Gitee:

- `schemaVersion`: `2`.
- `appId`: `"BlockHelm-Launcher"`.
- `channel`: `"release"` or `"beta"`.
- `versionName`: user-facing version, for example `1.2.3`.
- `versionCode`: numeric version used for comparisons, for example `1020399`.
- `publishedAt`: publish time in ISO 8601 format.
- `mandatory`: whether this update is marked mandatory.
- `minSupportedVersionCode`: local versions below this value are marked mandatory.
- `releasePageUrl`: optional HTTPS release page URL (falls back to GitHub Releases if omitted or invalid).
- `releaseNotes`: Markdown copied from the matching notes file.
- `assets`: list of one or more build artifacts, matched dynamically by the client's `(platform, arch, deployment, packageType)`:
  - `platform`: target OS, for example `"windows"`.
  - `arch`: target CPU architecture, for example `"x64"` or `"arm64"`.
  - `deployment`: `"framework-dependent"` or `"self-contained"`.
  - `packageType`: package format, for example `"exe"`.
  - `fileName`: published executable file name.
  - `size`: executable size in bytes.
  - `sha256`: SHA-256 checksum used for download integrity verification.
  - `urls`: one or more HTTPS download mirrors, tried from lower `priority` to higher `priority`.

## Client Validation and Security Model

- Gitee is the first default update manifest source and GitHub is the fallback.
  The client validates each manifest independently and stops at the first
  structurally valid source; any network or validation failure falls through to
  the next source.
- Unknown JSON fields and assets that do not match the client's current
  `(platform, arch, deployment, packageType)` are ignored. If a valid manifest
  contains a newer version without a matching asset for the current environment,
  the client treats it as no available update and logs the skip.
- If a matching executable asset has invalid integrity metadata (`size`,
  `sha256`, `fileName`) or zero valid HTTPS download URLs, that manifest source
  fails validation and falls through to the next source.
- Download URLs are not restricted to a fixed host allowlist: any valid HTTPS
  mirror may be configured in `assets[].urls`. Individual malformed or non-HTTPS
  URL entries are skipped without rejecting the whole manifest as long as at
  least one valid HTTPS URL remains.
- Initial and redirected requests must use HTTPS (never downgrading to HTTP) and
  remain limited to 10 hops. Executable downloads reuse the adaptive segmented
  download transport (multi-threaded range downloads when supported by the
  mirror, seamless single-stream fallback otherwise), automatically fall back
  to the next mirror on any per-source failure (including HTTP 200 HTML login
  pages or checksum mismatches), and must match the manifest's exact byte size
  and SHA-256 hash before installation.

Because the manifest is unsigned, its size and SHA-256 values protect against
corrupt or mismatched executable downloads but do not provide an independent
authenticity guarantee if a manifest publishing account is compromised.

The Gitee repository is not a source-code mirror; its `update-manifests` branch
only stores `update/release/latest.v2.json`, `update/beta/latest.v2.json`, the
legacy `update/release/latest.json`, lightweight tags, and Release attachments.
Both providers receive the same local manifest bytes; the workflow reads each
copy back with cache-busting URLs and fails unless both copies are byte-identical.
