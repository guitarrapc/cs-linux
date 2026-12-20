# GitHub Actions

The workflows live in `.github/workflows/`. Every action is referenced by an
exact release tag (for example `actions/checkout@v7.0.1`), and the commit each
tag resolved to is recorded in `.github/workflows/actions.lock`, GitHub's
[workflow dependency lockfile](https://docs.github.com/en/actions/concepts/security/workflow-dependency-lockfiles).
The runner executes the locked commits, so a moved or rewritten tag upstream
cannot change what runs here.

| Workflow | Runs on | Does |
|---|---|---|
| `ci.yml` | push, pull request | Publishes `cslinux` (ReadyToRun), runs the smoke test and the tests |
| `release.yml` | `v*` tag; daily schedule (18:00 UTC) and `workflow_dispatch` for the nightly; pull request changing it or the packages' project files | Publishes `cslinux` (NativeAOT) for linux-x64, linux-arm64, osx-arm64, osx-x64, and (experimental: a failure leaves its zip out) win-x64 and win-arm64, runs the smoke test on each, and makes the tag's GitHub Release with the archives, `checksums.txt`, the NuGet packages and build provenance of each (SLSA, `actions/attest-build-provenance`; the release's copies of the packages are the attested ones, as nuget.org re-signs what it serves). It also packs the NuGet packages, the tool `CsLinux.Cli` (one NativeAOT package per system and the package pointing to them) and the library `CsLinux`, and stages them on nuget.org in the group `cs-linux-v<version>` (trusted publishing with OIDC and the `SYNCED_NUGET_USER` secret; a person promotes the group there; the library only once `LinuxWasm2Cs` is public on nuget.org). Once a day, when the commit differs from the newest nightly's (or always, with `workflow_dispatch`'s `force`), it publishes the same archives, `checksums.txt` and provenance as a pre-release `nightly-YYYYMMDD` (version `0.0.0-nightly.YYYYMMDD`, date in JST), without NuGet packages, and keeps the newest 7 nightlies. A pull request builds the Linux archives and packages only; macOS and Windows runners run only for a tag while the repository is private |
| `perf.yml` | pull request touching `src/`, the bench or itself; nightly (19:00 UTC) and `workflow_dispatch` | `scripts/bench/regress.sh` on x64 and arm64 runners: the embedded program built against the base and the head, run in turns as NativeAOT and under the JIT (first result, booting, CPU-bound guest work, a Lambda Web Function's cold start). A pull request fails when a row is slower by more than 15%; the nightly compares main with main a day before and with the newest release, posts the tables on the issue "Nightly performance" and opens "Performance regression on main" when a row is slower (`issues: write`). See [Regression checks](speed.md#regression-checks) |
| `actions-lock.yml` | push to main, pull request | `gh actions-lock --verify`: fails when `actions.lock` is stale or does not match upstream |
| `upstream-sync.yml` | every 6 hours, `workflow_dispatch`; pull request changing it, `scripts/upstream-sync.sh` or `docs/comparison/upstream.json` (dry run) | `scripts/upstream-sync.sh`: compares the upstream commits recorded in `docs/comparison/upstream.json` (goccy/go-linux, mayuki/Rulidot as a competitor, and pithings/unkernel as the kernel) with upstream's branch and, when upstream has moved, opens or updates one issue per upstream labelled `upstream-sync` listing the new commits, tags and changed files (see [Following upstream](#following-upstream)). It uses no actions, so its `actions.lock` entry is empty; it needs only `GITHUB_TOKEN` (`issues: write`) |

## Following upstream

Each repository follows a goccy project: wasm2cs follows
[goccy/wasm2go](https://github.com/goccy/wasm2go), linuxwasm2cs follows
[goccy/linuxwasm2go](https://github.com/goccy/linuxwasm2go), and cs-linux
follows [goccy/go-linux](https://github.com/goccy/go-linux). cs-linux also
watches [mayuki/Rulidot](https://github.com/mayuki/Rulidot), the competitor it must
stay faster than: its entry in `upstream.json` has `"kind": "competitor"` (with
`doc` and `speed`, the comparison page and the speed page), so its issue asks
for the comparison rows and, when the new commits can change speed (CPU engine,
JIT, hypervisor, start-up, a release), for the speed workloads to be run again on
both, instead of for a port. It also watches
[pithings/unkernel](https://github.com/pithings/unkernel)'s `main`, the kernel
and reference host (`"kind": "kernel"`), between releases: its issue asks for
host-side changes to follow and for JIT or emulator ideas to try for speed, and,
once a new release has reached the LinuxWasm2Cs package (linuxwasm2cs's own
`upstream-sync` issue translates it), for moving the package, the distro images
and the viewer assets to it together.
`docs/comparison/upstream.json` records the upstream commit the comparison
documents were last checked against. `upstream-sync.yml` checks upstream every
6 hours; when it has new commits, it opens an issue labelled `upstream-sync`
(or updates the open one in place) that lists them. The issue is the work item:
port what applies, update the rows in `docs/comparison/` the commits affect,
then move `commit` in `upstream.json` and "Versions compared" in
`docs/comparison/README.md` to the reviewed upstream commit in the pull request
that closes the issue.

To check by hand without touching issues: `scripts/upstream-sync.sh --dry-run`
(needs `gh` signed in and `jq`).

## Linting workflows

The workflows are checked with [seiton](https://github.com/guitarrapc/seiton),
configured by `.github/seiton.yaml`: each job sets its own `permissions:` and
`timeout-minutes`, `runs-on:` labels are versioned (`ubuntu-26.04`, `macos-26`; not
`-latest`), and `if:` conditions are wrapped in `${{ }}`. `uses:` refs stay
exact tags: seiton leaves the refs that `actions.lock` pins alone.

```sh
seiton --include-actions        # lint
seiton --fix --include-actions  # apply the safe fixes
```

A `# seiton: disable-step <rule>` comment marks an intentional exception, with
the reason above it.

## Updating an action

Dependabot (`.github/dependabot.yml`) opens a weekly pull request for new
action releases and regenerates the matching `actions.lock` entries in it.

To change a `uses:` by hand, or after adding a workflow:

```sh
gh extension install github/gh-actions-lock   # once
gh actions-lock                               # pin and rewrite actions.lock
gh actions-lock --verify                      # the same check CI runs
git add .github/workflows/
```

`actions.lock` is machine-generated; do not edit it by hand. Commit it together
with the workflow change. `gh actions-lock --verify-local` is an offline
coverage check for use before committing.
