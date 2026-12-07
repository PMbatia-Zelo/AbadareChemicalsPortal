# Release versioning (Abadare Recon Portal)

Zelo standard for every solution we build: each release has a proper version number, and the running portal shows it.

## The version number: MAJOR.MINOR.PATCH
| Part | When it changes | Example |
|---|---|---|
| MAJOR | A new product generation (big data or workflow changes) | 2.0.0 |
| MINOR | Each roadmap release (1.0 first live release: receipts, cheques, petty cash, supplier payments; 1.1 BC API …) | 1.1.0 |
| PATCH | Fixes or small changes to a release already deployed | 1.0.1 |
| 0.9.x | Test builds before 1.0.0 goes live | 0.9.0 |

- Set in **one place only**: `Directory.Build.props` → `<VersionPrefix>`.
- **Every build that is deployed gets its own version.** `build-release.ps1` tags the commit `v<version>` and refuses to
  build the same version from a different commit, so after any change you bump the patch (1.0.0 → 1.0.1).

## What the build stamps
`deploy\build-release.ps1`:
- version from `Directory.Build.props`, git commit (`-p:SourceRevisionId`), build time (`-p:BuildDate`);
- zip names `AbadareRecon-<yyyyMMdd-HHmm>-v<version>-<commit>.zip` and the matching server kit;
- `release.txt` in the package;
- an annotated git tag `v<version>` (push it: `git push origin v<version>`). Builds with uncommitted changes are marked
  `-dirty` and are not tagged — don't deploy those.

## What the server records
`deploy-release.ps1` writes `release.json` into the site (release name, environment test/live, deployed time, by whom).

## Where to see it
- **Footer of every page** and the sign-in page: `Abadare Recon Portal v0.9.0 · 7071685 · 7 Dec 2026 · TEST`.
  The environment is not shown on live.
- **TEST badge** in the top bar on the test site.
- `GET /api/version` (no sign-in) and `GET /api/health`.
- On the server: `C:\AbadareRecon\site-test\release.txt` and `release.json`.

## Release checklist
1. Bump `VersionPrefix` (MINOR for a roadmap release, PATCH for fixes).
2. Add the release to `CHANGELOG.md`.
3. Commit, push, `build-release.ps1`, `git push origin v<version>`.
4. Deploy to test, check the footer shows the new version, then live.
