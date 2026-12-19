#!/usr/bin/env bash
# Detects new commits in the upstream projects listed in docs/comparison/upstream.json
# and opens (or updates) one issue per upstream, labelled "upstream-sync", that lists
# what changed. The issue is the work item for catching up: updating
# docs/comparison, porting what applies, and moving the recorded commit forward.
#
# Each entry may set "kind": "port" (default) is a project this repository follows
# and ports from; "competitor" is a project we compare against and must stay ahead
# of on speed, so its issue asks for the comparison rows ("doc") and the speed
# workloads ("speed") instead; "kernel" (pithings/unkernel) is the kernel and
# reference host: its issue asks for host-side changes and JIT ideas to follow and,
# after a new release reaches the LinuxWasm2Cs package, for moving to it.
#
# Usage: scripts/upstream-sync.sh [--dry-run]
# Needs: gh (GH_TOKEN or GITHUB_TOKEN with issues: write), jq.
# Env:   GITHUB_REPOSITORY (owner/name of this repository; defaults to the origin remote)
set -euo pipefail

dry_run=0
[[ "${1:-}" == "--dry-run" ]] && dry_run=1

root="$(cd "$(dirname "$0")/.." && pwd)"
config="$root/docs/comparison/upstream.json"
label="upstream-sync"
max_commits=100
max_files=60

if [[ -z "${GITHUB_REPOSITORY:-}" ]]; then
  GITHUB_REPOSITORY="$(git -C "$root" remote get-url origin | sed -E 's#(\.git)?$##; s#^.*github\.com[:/]##')"
fi
repo="$GITHUB_REPOSITORY"

ensure_label() {
  [[ $dry_run == 1 ]] && return
  gh api "repos/$repo/labels/$label" --silent 2>/dev/null ||
    gh api "repos/$repo/labels" -f name="$label" -f color="1d76db" \
      -f description="New upstream changes to catch up with" --silent
}

# Writes the issue body for one upstream to stdout.
render_body() {
  local up="$1" branch="$2" base="$3" head="$4" cmp="$5" tags="$6" kind="$7" doc="$8" speed="$9"
  local ahead files_total
  ahead="$(jq '.ahead_by' <<<"$cmp")"
  files_total="$(jq '.files | length' <<<"$cmp")"

  cat <<MD
<!-- upstream-sync: $up -->
<!-- upstream-sync-head: $head -->
\`$up\` (\`$branch\`) has **$ahead new commit(s)** since the commit recorded in [\`docs/comparison/upstream.json\`](https://github.com/$repo/blob/main/docs/comparison/upstream.json).

| | Commit |
| --- | --- |
| Recorded | [\`${base:0:7}\`](https://github.com/$up/commit/$base) |
| Upstream now | [\`${head:0:7}\`](https://github.com/$up/commit/$head) |
| Diff | [\`${base:0:7}...${head:0:7}\`](https://github.com/$up/compare/$base...$head) |

MD

  if [[ -n "$tags" ]]; then
    echo "### New tags"
    echo
    echo "$tags"
    echo
  fi

  echo "### Commits"
  echo
  echo "| Commit | Date | Subject |"
  echo "| --- | --- | --- |"
  # Upstream PR numbers are shown as code so that this issue does not
  # cross-reference (and notify) the upstream repository.
  jq -r --arg up "$up" --argjson n "$max_commits" '
    .commits | reverse | .[:$n][] |
    "| [`\(.sha[0:7])`](https://github.com/\($up)/commit/\(.sha)) | \(.commit.committer.date[0:10]) | " +
    ((.commit.message | split("\n")[0]
      | gsub("\\|"; "\\|")
      | gsub("@"; "@​")
      | gsub("\\(#(?<n>[0-9]+)\\)"; "(`#\(.n)`)")
      | gsub("(?<!`)#(?<n>[0-9]+)"; "`#\(.n)`")) ) + " |"' <<<"$cmp"
  if (( ahead > max_commits )); then
    echo
    echo "Only the newest $max_commits are listed; see the diff link for the rest."
  fi
  echo

  echo "### Files changed ($files_total)"
  echo
  echo "By top-level directory (additions / deletions):"
  echo
  echo "| Path | Files | + | - |"
  echo "| --- | ---: | ---: | ---: |"
  jq -r '
    .files | group_by(.filename | if test("/") then split("/")[0] + "/" else . end)[] |
    "| `\(.[0].filename | if test("/") then split("/")[0] + "/" else . end)` | \(length) | \(map(.additions) | add) | \(map(.deletions) | add) |"' <<<"$cmp"
  echo
  echo "<details><summary>Files</summary>"
  echo
  jq -r --argjson n "$max_files" '.files | sort_by(-(.changes))[:$n][] | "- `\(.filename)` (\(.status), +\(.additions) -\(.deletions))"' <<<"$cmp"
  if (( files_total > max_files )); then
    echo "- ... and $((files_total - max_files)) more"
  fi
  echo
  echo "</details>"
  echo

  local hints
  if [[ "$kind" == "competitor" ]]; then
  hints="$(jq -r --arg tags "$tags" --arg doc "$doc" --arg speed "$speed" '
    [.files[].filename] as $f |
    [ (if $tags != "" then "- New release tag: re-run the workloads in `\($speed)` against it." else empty end),
      (if any($f[]; test("perf|bench|[Pp]erformance")) then "- Their performance docs or benchmarks changed: compare their numbers with ours in `\($speed)`." else empty end),
      (if any($f[]; test("(^|/)(cpu|[Jj]it|[Ee]ngine|[Hh]ypervisor|[Kk]vm|[Hh]vf|[Ww]hp)")) then "- Their CPU engine or hypervisor code changed: this can move speed; re-measure and read what they did (ideas to adopt)." else empty end),
      (if any($f[]; test("^README\\.md$|^docs/")) then "- Their README or docs changed: update the rows in `\($doc)`." else empty end),
      (if any($f[]; test("^kernel/")) then "- Their kernel patches changed: check `\($doc)` and whether linuxwasm2cs should follow." else empty end)
    ] | .[]' <<<"$cmp")"
  elif [[ "$kind" == "kernel" ]]; then
  hints="$(jq -r --arg tags "$tags" '
    [.files[].filename] as $f |
    [ (if $tags != "" then "- New release tag: linuxwasm2cs opens its own issue to translate it; once a LinuxWasm2Cs package with it is out, move this repository to it (see below)." else empty end),
      (if any($f[]; test("^src/")) then "- `src/` changed (kwemu, the guest CPU: `a64/`, `cpu/`, `emu/`): read the JIT and emulator changes for ideas the block JIT (`--jit=block`) can adopt, and for guest behavior it must match." else empty end),
      (if any($f[]; test("^kernel/|^include/")) then "- `kernel/` or `include/` changed: the kernel or its host contract changes at the next release; check the host imports this repository implements." else empty end),
      (if any($f[]; test("^js/core/")) then "- `js/core/` changed: the reference host. Compare with our host (devices, VA-API/GL viewer assets, snapshots, disks) and follow what applies." else empty end),
      (if any($f[]; test("^guest/|^va/|^gl/|^vk/")) then "- `guest/`, `va/`, `gl/` or `vk/` changed: distro images or GPU/video guest pieces may differ at the next release." else empty end),
      (if any($f[]; test("^\\.agents/")) then "- `.agents/` changed: upstream design notes (SMP contract, JIT, status); read for changes to the contract or plans." else empty end)
    ] | .[]' <<<"$cmp")"
  else
  hints="$(jq -r '
    [.files[].filename] as $f |
    [ (if any($f[]; test("^README\\.md$")) then "- Upstream `README.md` changed: our README mirrors it section by section; port the change." else empty end),
      (if any($f[]; test("^docs/")) then "- Upstream `docs/` changed: mirror the matching page in our `docs/`." else empty end),
      (if any($f[]; test("^\\.github/")) then "- Upstream CI or release workflows changed: check whether ours should follow (see `docs/github-actions.md`)." else empty end),
      (if any($f[]; test("_test\\.go$")) then "- Upstream tests changed: they may describe behavior we should match or test too." else empty end)
    ] | .[]' <<<"$cmp")"
  fi
  if [[ -n "$hints" ]]; then
    echo "### Hints"
    echo
    echo "$hints"
    echo
  fi

  if [[ "$kind" == "competitor" ]]; then
  cat <<MD
### How to close this issue

\`$up\` is a competitor, not a project we port from: this repository must stay faster than it.

1. Read each commit and decide what it means: a feature or design change to note, a speed change to measure, an idea worth trying here, or nothing.
2. Update the rows it affects in \`$doc\` (English).
3. When the commits can change speed (CPU engine, JIT, hypervisor, start-up, a release), run the workloads in \`$speed\` on its new version and on this repository's main, side by side, and add the results there with the versions used. If it is now ahead on any workload, open an issue for closing that gap and link it here.
4. In the last pull request, move \`commit\` for \`$up\` in \`docs/comparison/upstream.json\` to the commit that was reviewed, update "Versions compared" in \`docs/comparison/README.md\`, and write \`Closes #<this issue>\` in its description.

If it moves again before this is closed, this issue is updated in place.
This issue is opened and updated by \`.github/workflows/upstream-sync.yml\`.
MD
    return
  fi
  if [[ "$kind" == "kernel" ]]; then
  cat <<MD
### How to close this issue

\`$up\` is the kernel and reference host: linuxwasm2cs translates its releases (its own \`upstream-sync\` issue moves the kernel); this repository runs that kernel and pins the same release for distro images and viewer assets.

1. Read each commit and decide what it means: a host-side change to follow, a JIT or emulator idea to try for speed (measure it with the workloads in \`docs/comparison/speed.md\`, AOT build), a fix the block JIT must match, or nothing. Larger work gets its own issue, linked here.
2. If a new release is listed and a LinuxWasm2Cs package translating it is published, move to it in one pull request: the \`LinuxWasm2Cs\` package version, \`Distros.Release\`, \`VirglAssets\` and \`scripts/build-viewer-js.sh\` (re-run it), \`THIRD-PARTY.md\`; run the tests and compare speed before and after. Otherwise leave this to the next release.
3. In the last pull request, move \`commit\` for \`$up\` in \`docs/comparison/upstream.json\` to the commit that was reviewed and write \`Closes #<this issue>\` in its description.

If it moves again before this is closed, this issue is updated in place.
This issue is opened and updated by \`.github/workflows/upstream-sync.yml\`.
MD
    return
  fi
  cat <<MD
### How to close this issue

1. Read each commit and decide what it means for this repository: a change to port, a feature to note, or nothing.
2. Update the rows it affects in \`docs/comparison/\` (English), and port what applies, in one or more pull requests. Larger work can get its own issue, linked here.
3. In the last pull request, move \`commit\` for \`$up\` in \`docs/comparison/upstream.json\` to the upstream commit that was reviewed, update "Versions compared" in \`docs/comparison/README.md\`, and write \`Closes #<this issue>\` in its description.

If upstream moves again before this is closed, this issue is updated in place.
This issue is opened and updated by \`.github/workflows/upstream-sync.yml\`.
MD
}

ensure_label
count="$(jq '.upstreams | length' "$config")"
for ((i = 0; i < count; i++)); do
  up="$(jq -r ".upstreams[$i].repository" "$config")"
  base="$(jq -r ".upstreams[$i].commit" "$config")"
  branch="$(jq -r ".upstreams[$i].branch // empty" "$config")"
  kind="$(jq -r ".upstreams[$i].kind // \"port\"" "$config")"
  doc="$(jq -r ".upstreams[$i].doc // \"docs/comparison/\"" "$config")"
  speed="$(jq -r ".upstreams[$i].speed // \"docs/comparison/\"" "$config")"
  [[ -z "$branch" ]] && branch="$(gh api "repos/$up" --jq .default_branch)"

  head="$(gh api "repos/$up/commits/$branch" --jq .sha)"
  echo "$up@$branch: recorded ${base:0:7}, upstream ${head:0:7}"

  marker="<!-- upstream-sync: $up -->"
  # Open issues are listed without the labels filter, which was seen to leave out an issue
  # that has the label (cs-linux #215, opened a second time as #222); the label is checked here.
  existing="$(gh api "repos/$repo/issues?state=open&per_page=100" |
    jq -r --arg m "$marker" --arg l "$label" '[.[] | select(.pull_request | not) | select(any(.labels[]; .name == $l)) | select((.body // "") | contains($m))][0] | if . then "\(.number) \(.body | capture("upstream-sync-head: (?<h>[0-9a-f]+)").h // "")" else "" end')"
  number="${existing%% *}"
  issue_head="${existing#* }"

  if [[ "$head" == "$base" ]]; then
    echo "  up to date"
    continue
  fi
  if [[ -n "$number" && "$issue_head" == "$head" ]]; then
    echo "  issue #$number already lists ${head:0:7}"
    continue
  fi

  if ! cmp="$(gh api "repos/$up/compare/$base...$head")"; then
    echo "  compare failed (was the recorded commit rewritten upstream?)" >&2
    cmp='{"ahead_by":"?","commits":[],"files":[]}'
  fi
  ahead="$(jq -r '.ahead_by' <<<"$cmp")"
  status="$(jq -r '.status // "ahead"' <<<"$cmp")"
  if [[ "$status" == "behind" || "$status" == "identical" ]]; then
    echo "  recorded commit is not behind upstream ($status)"
    continue
  fi

  shas="$(jq -c '[.commits[].sha]' <<<"$cmp")"
  tags="$(gh api "repos/$up/tags?per_page=100" |
    jq -r --argjson s "$shas" --arg up "$up" '.[] | select(.commit.sha as $c | $s | index($c)) | "- [`\(.name)`](https://github.com/\($up)/releases/tag/\(.name))"')"

  title="Catch up with $up: $ahead new commit(s) (${base:0:7}..${head:0:7})"
  body="$(render_body "$up" "$branch" "$base" "$head" "$cmp" "$tags" "$kind" "$doc" "$speed")"
  if (( ${#body} > 60000 )); then
    body="${body:0:60000}"$'\n\n(truncated)'
  fi

  if [[ $dry_run == 1 ]]; then
    echo "  [dry run] would ${number:+update #$number}${number:-open an issue}: $title"
    echo "----- body -----"
    echo "$body"
    echo "----------------"
  elif [[ -n "$number" ]]; then
    gh api -X PATCH "repos/$repo/issues/$number" -f title="$title" -f body="$body" --silent
    echo "  updated #$number"
  else
    url="$(gh api "repos/$repo/issues" -f title="$title" -f body="$body" -f "labels[]=$label" --jq .html_url)"
    echo "  opened $url"
  fi
done
