#!/usr/bin/env bash
#
# Rig Unity smoke (P53 §6, §10; P100 §7).
#
# Proves the whole SDK half of a rig against the rig's own deployment:
#
#   1. `neo pull` of the rig's sample, through the rig's own CLI,
#   2. `neo export` of it into the HelloWorld sample,
#   3. headless ingest of that export (NeoComposeBatchSync),
#   4. the acceptance criterion binding a rig has to satisfy — syncing a bound
#      rig changes NO tracked Unity config or generated output, because the rig
#      overlay is ephemeral and the canonical sample IDs never move.
#
# The CLI must be signed in to the rig (`npm run agent:login` in the rig's
# neo-compose worktree), and the rig app has to be serving — start it with
# `npm run agent:dev` there. Unity itself never signs in.
#
# Do not run this while the sample is open in the Editor: only one Unity may
# hold a project directory at a time.
#
#   scripts/agent-unity-smoke.sh

set -euo pipefail

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project_path="$repository_root/samples/HelloWorld"
project_json=samples/HelloWorld/Assets/Resources/Neo/project.json
initial_project_status="$(git -C "$repository_root" status --porcelain -- "$project_json")"

if [[ $# -gt 0 ]]; then
  echo "Unknown argument: $1 (this script takes none)" >&2
  exit 2
fi

fail() {
  echo "$1" >&2
  exit 1
}

for tool in node npm curl git; do
  command -v "$tool" >/dev/null 2>&1 || fail "$tool was not found on PATH; the rig smoke needs it."
done

# --- rig -------------------------------------------------------------------
# Same resolution order Unity itself uses: the explicit environment override
# wins, otherwise the gitignored pointer at this worktree's root.
manifest_path="${NEO_COMPOSE_RIG_MANIFEST:-}"
if [[ -z "$manifest_path" ]]; then
  pointer_path="$repository_root/.neo-rig"
  [[ -f "$pointer_path" ]] || fail "$repository_root carries no .neo-rig pointer. Run scripts/agent-setup first."
  manifest_path="$(node -e '
const { readFileSync } = require("node:fs");
const pointer = JSON.parse(readFileSync(process.argv[1], "utf8"));
if (typeof pointer.manifestPath !== "string" || pointer.manifestPath === "") {
  console.error(`${process.argv[1]} has no manifestPath.`);
  process.exit(1);
}
process.stdout.write(pointer.manifestPath);
' "$pointer_path")"
fi
[[ -f "$manifest_path" ]] || fail "Rig manifest $manifest_path does not exist. Rerun scripts/agent-setup."

read -r rig_id web_origin deployment_name seed_id coordinator_path < <(node -e '
const { readFileSync } = require("node:fs");
const manifest = JSON.parse(readFileSync(process.argv[1], "utf8"));
if (manifest.formatVersion !== 2) {
  console.error(`Rig manifest declares formatVersion ${manifest.formatVersion}; this script understands 2.`);
  process.exit(1);
}
process.stdout.write(
  `${manifest.rigId} ${manifest.web.origin} ${manifest.deployment.name} ${manifest.seed?.id ?? "(unseeded)"} ${manifest.repositories.neoCompose.path}\n`,
);
' "$manifest_path")

echo "Rig $rig_id → deployment $deployment_name ($web_origin), seed $seed_id"
echo "Manifest: $manifest_path"

# --- preconditions ---------------------------------------------------------
# curl writes "000" through -w on a connection failure AND exits non-zero, so
# an `|| echo` fallback would concatenate two statuses into one unusable
# string. Take whatever curl printed and require it to look like a served
# response instead.
app_status="$(curl -sS -o /dev/null -w '%{http_code}' --max-time 10 "$web_origin/auth/sign-in" 2>/dev/null || true)"
if [[ ! "$app_status" =~ ^[1-4][0-9][0-9]$ ]]; then
  fail "The rig app at $web_origin is not serving (status ${app_status:-none}). Start it with \"npm run agent:dev\" in the rig's neo-compose worktree."
fi

# --- unity editor ----------------------------------------------------------
# "It exists and is executable" is NOT enough to launch something as an
# editor. This host carries a same-named CLI SHIM at ~/.unity/bin/Unity that
# answers `error: unknown option '-version'` and rejects -batchmode outright,
# so a bare `command -v Unity` can hand back a binary that dies instantly —
# observed 2026-08-11.
#
# Same policy as resolveUnityEditor() in neo-compose's
# scripts/agent-rig/unity-login.mts: UNITY_EDITOR is authoritative when set,
# otherwise the Hub install for the version the sample pins, then PATH. Every
# candidate is validated with a `-version` probe before it is accepted.

# 15s: a real editor answers -version in well under a second, and the shim
# this guards against answers instantly. The deadline only has to outlast a
# cold page-in of the binary, not any Unity work.
unity_version_probe_deciseconds=150

project_version=""
version_file="$project_path/ProjectSettings/ProjectVersion.txt"
if [[ -f "$version_file" ]]; then
  project_version="$(awk '/^m_EditorVersion:/ { print $2; exit }' "$version_file")"
fi

unity_hub_editor_path() {
  if [[ "$(uname -s)" == Linux ]]; then
    echo "$HOME/Unity/Hub/Editor/$1/Editor/Unity"
  else
    echo "/Applications/Unity/Hub/Editor/$1/Unity.app/Contents/MacOS/Unity"
  fi
}

remediation="Set UNITY_EDITOR to the Unity ${project_version:-editor} executable"
if [[ -n "$project_version" ]]; then
  remediation="$remediation (Unity Hub installs it at $(unity_hub_editor_path "$project_version"))"
fi
remediation="$remediation. Note that ~/.unity/bin/Unity is a non-editor CLI shim, not an editor: it rejects -batchmode and exits immediately, so it can never run this smoke."

# Probes one candidate. Prints nothing and returns 0 when it is a real editor;
# otherwise prints the reason it is not, phrased for a human, and returns 1.
probe_unity_editor() {
  local candidate="$1" source="$2"
  if [[ ! -e "$candidate" ]]; then
    echo "$candidate ($source) does not exist"
    return 1
  fi
  if [[ ! -x "$candidate" ]]; then
    echo "$candidate ($source) is not executable"
    return 1
  fi
  local probe_log
  probe_log="$(mktemp "${TMPDIR:-/tmp}/neo-unity-version-probe.XXXXXX")"
  # Deliberately unpiped: a pipeline would replace the probe's exit status,
  # and what the binary actually did is the whole signal here. macOS ships no
  # timeout(1), so the deadline is enforced below by polling the child.
  "$candidate" -version >"$probe_log" 2>&1 &
  local probe_pid=$!
  local waited=0
  while kill -0 "$probe_pid" 2>/dev/null &&
    ((waited < unity_version_probe_deciseconds)); do
    sleep 0.1
    waited=$((waited + 1))
  done
  if kill -0 "$probe_pid" 2>/dev/null; then
    kill -9 "$probe_pid" 2>/dev/null || true
    wait "$probe_pid" 2>/dev/null || true
    rm -f "$probe_log"
    echo "$candidate ($source) did not answer -version within $((unity_version_probe_deciseconds / 10))s"
    return 1
  fi
  wait "$probe_pid" 2>/dev/null || true
  # A real editor answers -version with nothing but its version.
  if grep -Eq '^[[:space:]]*[0-9]+\.[0-9]+\.[0-9]+[abfpx][0-9]+[[:space:]]*$' "$probe_log"; then
    rm -f "$probe_log"
    return 0
  fi
  local first
  first="$(head -n 1 "$probe_log")"
  rm -f "$probe_log"
  echo "$candidate ($source) answered -version with \"${first:-(no output)}\" instead of a Unity version, so it is not an editor binary (the ~/.unity/bin/Unity CLI shim answers exactly like this and rejects -batchmode)"
  return 1
}

unity_editor=""
unity_editor_source=""
if [[ -n "${UNITY_EDITOR:-}" ]]; then
  # An explicit operator override that turns out to be unusable is an ERROR,
  # never a reason to quietly launch some other editor: the whole point of
  # setting UNITY_EDITOR is to choose the binary.
  if rejection="$(probe_unity_editor "$UNITY_EDITOR" UNITY_EDITOR)"; then
    unity_editor="$UNITY_EDITOR"
    unity_editor_source="UNITY_EDITOR"
  else
    fail "UNITY_EDITOR does not name a usable Unity editor: $rejection. $remediation"
  fi
else
  candidates=()
  if [[ -n "$project_version" ]]; then
    candidates+=("$(unity_hub_editor_path "$project_version")|unity-hub")
  fi
  path_unity="$(command -v Unity || true)"
  if [[ -n "$path_unity" ]]; then
    candidates+=("$path_unity|PATH")
  fi
  ((${#candidates[@]} > 0)) || fail "No Unity editor could be located. $remediation"
  rejections=()
  for entry in "${candidates[@]}"; do
    candidate="${entry%%|*}"
    candidate_source="${entry##*|}"
    if rejection="$(probe_unity_editor "$candidate" "$candidate_source")"; then
      unity_editor="$candidate"
      unity_editor_source="$candidate_source"
      break
    fi
    rejections+=("  - $rejection")
  done
  if [[ -z "$unity_editor" ]]; then
    fail "No usable Unity editor was found. Rejected:
$(printf '%s\n' "${rejections[@]}")
$remediation"
  fi
fi

echo "Unity editor: $unity_editor ($unity_editor_source, ${project_version:-unknown version})"

log_dir="${TMPDIR:-/tmp}"
log_dir="${log_dir%/}"

# Runs one batchmode entry point to completion and reports the marker line.
# -quit is deliberately absent: the entry point exits the editor itself.
run_batch_method() {
  local label="$1" method="$2" marker="$3" log_file="$4"
  echo
  echo "== $label =="
  echo "Unity log: $log_file"
  local started exit_code=0
  started="$(date +%s)"
  "$unity_editor" \
    -batchmode \
    -nographics \
    -projectPath "$project_path" \
    -executeMethod "$method" \
    -logFile "$log_file" || exit_code=$?
  local elapsed=$(( $(date +%s) - started ))
  if [[ $exit_code -ne 0 ]]; then
    echo "$label failed after ${elapsed}s (Unity exited $exit_code). Log tail:" >&2
    grep -F "$marker" "$log_file" >&2 || true
    tail -n 80 "$log_file" >&2
    exit 1
  fi
  if ! grep -qF "$marker end: success" "$log_file"; then
    echo "$label exited 0 but never logged \"$marker end: success\" after ${elapsed}s. Log tail:" >&2
    grep -F "$marker" "$log_file" >&2 || true
    tail -n 80 "$log_file" >&2
    exit 1
  fi
  echo "$label succeeded in ${elapsed}s:"
  grep -F "$marker" "$log_file"
}

# --- 1-2. pull and export ------------------------------------------------
# The rig's own `neo`, in the rig's CLI workspace: a working copy of the seeded
# sample under the rig's credential namespace.
run_rig_cli() {
  echo
  echo "== neo $* =="
  (cd "$coordinator_path" && npm run --silent agent:cli -- "$@") || fail "neo $* failed."
}

run_rig_cli pull
run_rig_cli export --unity-project "$project_path"

# --- 3. headless ingest ----------------------------------------------------
run_batch_method \
  "Headless ingest" \
  "NeoCompose.Unity.Editor.NeoComposeBatchSync.Run" \
  "[NeoComposeBatchSync]" \
  "$log_dir/neo-compose-rig-sync.$rig_id.log"

# --- 4. binding changes no tracked output ----------------------------------
# Compare tracked config, generated C#, project data, imported assets and
# settings. A seed refresh can change an export record's timestamps alone.
# Unity's untracked Library/Temp output and the gitignored runtime secret
# are outside the comparison.
#
# The IDE solution/project files that live beside them are NOT part of it
# either: Unity rewrites them whenever it opens the project (`*.csproj` is
# gitignored for exactly that reason, `HelloWorld.slnx` is not), and that churn
# says nothing about the rig. It is reported, not failed on.
echo
echo "== Tracked Unity output =="
config_paths=(
  samples/HelloWorld/Assets
  samples/HelloWorld/ProjectSettings
  samples/HelloWorld/Packages
)
if [[ "$(git -C "$repository_root" status --porcelain -- "$project_json")" == " M $project_json" ]] &&
   git -C "$repository_root" show "HEAD:$project_json" |
     node "$repository_root/scripts/compare-export-stamps.mjs" "$repository_root/$project_json"; then
  echo "The exported project matches after ignoring record timestamps."
  if [[ -z "$initial_project_status" ]]; then
    git -C "$repository_root" restore --worktree -- "$project_json"
  else
    config_paths+=(":(exclude)$project_json")
  fi
fi
dirty="$(git -C "$repository_root" status --porcelain --untracked-files=no -- "${config_paths[@]}")"
if [[ -n "$dirty" ]]; then
  echo "Syncing the rig changed tracked sample output, which binding a rig must not do:" >&2
  echo "$dirty" >&2
  echo >&2
  git -C "$repository_root" --no-pager diff --stat -- "${config_paths[@]}" >&2
  echo >&2
  echo "Two very different causes look the same here. If the endpoints or the" >&2
  echo "project/version/channel identifiers moved, the rig overlay leaked into a" >&2
  echo "committed asset, and that is an SDK bug. If only project content moved," >&2
  echo "seed $seed_id and the committed sample disagree, and one of them has to be" >&2
  echo "reconciled. Diff before deciding which." >&2
  exit 1
fi
echo "Syncing rig $rig_id preserved the tracked Unity configuration and generated content."

other="$(git -C "$repository_root" status --porcelain --untracked-files=no -- samples/HelloWorld ':(exclude)samples/HelloWorld/Assets' ':(exclude)samples/HelloWorld/ProjectSettings' ':(exclude)samples/HelloWorld/Packages')"
if [[ -n "$other" ]]; then
  echo "Note: opening the project also rewrote tracked IDE scaffolding (not rig-related):"
  echo "$other"
fi

echo
echo "Rig Unity smoke passed for $rig_id."
