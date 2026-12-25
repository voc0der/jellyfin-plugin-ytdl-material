# Contributing to *jellyfin-plugin-ytdl-material*

Issues and pull requests are welcome!

## Getting Started

1. Fork the repository
2. Create a feature branch from `main`
3. Make your changes
4. Submit a pull request

## Building

```bash
dotnet build --configuration Release
```

The settings page is `Configuration/configPage.html`, embedded in the DLL, so a change to it needs
a rebuild to reach a server. There is no JavaScript build step.

## Testing

Two layers, both run by CI. The C# tests live outside the plugin project's directory so that
`dotnet build` at the repository root still resolves to the plugin alone, so give them an
explicit path:

```bash
dotnet test tests/Jellyfin.Plugin.YtdlMaterial.Tests --configuration Release
```

`tests/e2e` drives the plugin in a real Jellyfin against a stand-in ytdl-material. It is the only
test of what Jellyfin does with the plugin's items: whether a scan keeps them, whether playback
goes through Jellyfin, whether blocked tags really keep one user from another's videos, and
whether the library shows under My Media. Run it after any change to how items, playlists,
access or playback work; see [tests/e2e/README.md](tests/e2e/README.md). CI runs it for every
change to the plugin's code.

The rules in [docs/DESIGN.md](docs/DESIGN.md) are requirements: never remove anything because of
a failed or incomplete read, never let a client reach ytdl-material, never fall back to another
account's view. A change that breaks one of them is a bug even if every test passes.

## Fuzzing

The fuzz tests feed the signed stream and playback links, the URLs that ytdl-material's credentials
are sent to and the log sanitizer thousands of hostile variations, each checked against the rules
in `docs/DESIGN.md`. A plain `dotnet test` runs 64 inputs per test; the **Fuzz** workflow runs
2,000, and 10,000 weekly. To run or replay a campaign:

```bash
FUZZ_SEED=7331 FUZZ_ITERATIONS=2000 dotnet test tests/Jellyfin.Plugin.YtdlMaterial.Tests \
  --configuration Release --filter 'Category=Fuzz'
```

A failure writes the input, seed and iteration to `artifacts/fuzz/<target>.json` (or
`FUZZ_ARTIFACTS`), and the workflow keeps them as an artifact. Fix the check, then add the input as
a unit test beside the others it belongs with.

## Coverage

The coverage badge in the README is a **manually updated** number, measured the same way as the
other plugins in this family: coverlet's overall line rate of a Release test run, with no
exclusions. Refresh it in the same commit as any change that moves it meaningfully.

Lint fails when that line coverage is below **100%** (`coverage-minimum` in
`.github/workflows/lint.yml`), counted from the same Release run without rounding.

```bash
dotnet test tests/Jellyfin.Plugin.YtdlMaterial.Tests \
  --configuration Release \
  --collect:"XPlat Code Coverage" \
  --results-directory /tmp/ytdl-material-coverage
```

The badge number is the top-level `line-rate` attribute of the `coverage.cobertura.xml` written
under that directory, as a percentage, rounded to the nearest whole number:

```bash
python3 - <<'EOF'
import glob, xml.etree.ElementTree as ET
report = glob.glob("/tmp/ytdl-material-coverage/**/coverage.cobertura.xml", recursive=True)[0]
root = ET.parse(report).getroot()
rate = float(root.get("line-rate")) * 100
print("line-rate %.2f%% (%s/%s lines) -> badge %d%%" % (
    rate, root.get("lines-covered"), root.get("lines-valid"), round(rate)))
EOF
```

Badge colours: `brightgreen` at or above 95, `green` under 95, `yellowgreen` under 85, `yellow`
under 75, `orange` under 60.

## Plugin GUID Safety

Before the first release, and any time plugin metadata changes, verify that the plugin GUID is
consistent and not already used by a known catalog:

Lint and every release run the shared check. To run it yourself, with
[voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins) checked out beside this repository:

```bash
GUID_FILES="Plugin.cs Configuration/configPage.html" \
  ../jellyfin-plugins/plugin-ci/check-guid.sh --remote
```

Do not copy GUIDs from Jellyfin's plugin template or from another plugin repository.

## Linting

Run lint checks locally before opening a PR:

```bash
dotnet format whitespace --verify-no-changes
dotnet format style --verify-no-changes --severity warn
dotnet format tests/Jellyfin.Plugin.YtdlMaterial.Tests/Jellyfin.Plugin.YtdlMaterial.Tests.csproj whitespace --verify-no-changes
dotnet format tests/Jellyfin.Plugin.YtdlMaterial.Tests/Jellyfin.Plugin.YtdlMaterial.Tests.csproj style --verify-no-changes --severity warn
```

## Reporting Issues

- Search existing issues before opening a new one
- Include the Jellyfin version, the ytdl-material version, and whether it runs in multi-user mode
- The settings page's status lines and **Test connection** results help, as does the Jellyfin log
  with **Debug logging** on. Neither ever contains the admin key

## Rules

- Keep branches, commits, and PRs focused. Do not mix unrelated local changes into the same PR.
- Use semantic names by default.

## Naming

- Branches: `fix/<scope>-<summary>`, `feat/<scope>-<summary>`, `refactor/<scope>-<summary>`
- Commits: `fix(scope): summary`, `feat(scope): summary`, `refactor(scope): summary`
- PR titles: `fix(scope): summary`, `feat(scope): summary`, `refactor(scope): summary`

## Pull Requests

- Keep changes focused and minimal
- Test against a running Jellyfin instance before submitting
- Describe what your PR changes and why
- Merging to `main` does not publish anything by itself. Add the `release` label before merging to cut a new tag and release; unlabelled changes go out with the next labelled merge

## Release Metadata

- `manifest.json` is updated by the release workflow when a new version is published.

## CI

The workflows in `.github/workflows` call the shared plugin workflows in
[voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins/blob/main/plugin-ci/README.md),
which build, test, scan and release every plugin in the catalogue the same way. This repository
supplies their inputs, and `build.sh`, which runs the tests, builds the plugin and packages the
installable archive into `artifacts/`:

```bash
./build.sh                  # versioned as the project file says
VERSION=1.0.0.1 ./build.sh  # what a release does
```

Every pull request's **Build and Release** run keeps a develop build as an artifact, versioned
`0.0.0.<pull request>` so it can never outrank a release, for trying it on a server before it
merges. `<JellyfinTargetAbi>` is the Jellyfin ABI the archive and the catalogue declare; revisit
it whenever the Jellyfin packages move.

## LLM Disclosure

This project uses LLM-assisted development. Contributions generated with AI assistance are
welcome, but please review and test all code before submitting.
