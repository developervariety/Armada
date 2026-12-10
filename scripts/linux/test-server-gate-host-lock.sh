#!/usr/bin/env bash
#
# Behaviour tests for the host lock of scripts/linux/server-gate.sh.
#
# The gate session's script is the REMOTE here-document inside server-gate.sh, which runs on the gate host over
# ssh. These tests run that exact script body locally, against a lock path in a temporary directory, with a stub
# dotnet on PATH and no gate repository, so a run takes the lock, fails at its first fetch and exits through its
# own exit trap. No ssh, network, build or real host lock is used.
#
#   1. A regular file at the lock path is refused at once with its type named, and is left byte-for-byte and
#      inode-for-inode in place (a gate must never wait on it forever or remove it).
#   2. A symbolic link at the lock path is refused and left in place.
#   3. An absent lock path is taken as a directory with an owner file naming this gate, and released on exit.
#   4. A lock directory whose owner process is gone is taken over and released.
#   5. A gate started with --lock-held refuses a regular file at the lock path as well.
#
# Usage: scripts/linux/test-server-gate-host-lock.sh [path-to-server-gate.sh]
# Exit code 0 when every case passes.
#
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
GATE_SCRIPT="${1:-$SCRIPT_DIR/server-gate.sh}"
if [ ! -f "$GATE_SCRIPT" ]; then echo "No gate script at $GATE_SCRIPT" >&2; exit 2; fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# A case must not wait on a lock it should refuse: a run still going after this many seconds is a failure.
CASE_LIMIT_SECONDS=30

passed=0
failed=0
pass() { echo "PASS  $1"; passed=$((passed + 1)); }
fail() { echo "FAIL  $1"; echo "      $2"; failed=$((failed + 1)); }

# The text of one here-document of the gate script, from the line that opens it to its terminator.
extract_heredoc() {
  local opener="$1" terminator="$2"
  awk -v opener="$opener" -v terminator="$terminator" '
    found && $0 == terminator { exit }
    found { print }
    index($0, opener) { found = 1 }
  ' "$GATE_SCRIPT"
}

remote_body="$(extract_heredoc "<<'REMOTE'" "REMOTE")"
disk_script="$(extract_heredoc "<<'DISK_ADMISSION'" "DISK_ADMISSION")"
lock_type_script="$(extract_heredoc "<<'HOST_LOCK_TYPE'" "HOST_LOCK_TYPE")"
if [ -z "$remote_body" ] || [ -z "$disk_script" ]; then
  echo "Could not read the gate session script from $GATE_SCRIPT" >&2
  exit 2
fi
printf '%s\n' "$remote_body" > "$work/remote.sh"

mkdir -p "$work/bin"
cat > "$work/bin/dotnet" <<'STUB'
#!/bin/sh
exit 0
STUB
chmod +x "$work/bin/dotnet"

# Run the gate session script once. Arguments: case name, lock path, lock-held flag. Writes the output to
# $work/<case>.out and the exit code to $work/<case>.code, or "timeout" when the run had to be stopped.
run_gate_session() {
  local name="$1" lock="$2" held="$3" scratch="$work/$1-scratch" pid waited=0
  mkdir -p "$scratch"
  (
    export PATH="$work/bin:$PATH"
    export HOME="$work/home"
    exec bash "$work/remote.sh" "$scratch" "0123456789abcdef0123456789abcdef01234567" "" "$lock" "$held" "0" \
      "test-ref" "1" "$disk_script" "" "$lock_type_script" < /dev/null > "$work/$name.out" 2>&1
  ) &
  pid=$!
  while kill -0 "$pid" 2>/dev/null; do
    if [ "$waited" -ge "$((CASE_LIMIT_SECONDS * 10))" ]; then
      kill -TERM "$pid" 2>/dev/null
      sleep 1
      kill -KILL "$pid" 2>/dev/null
      wait "$pid" 2>/dev/null
      echo "timeout" > "$work/$name.code"
      return
    fi
    sleep 0.1
    waited=$((waited + 1))
  done
  wait "$pid"
  echo "$?" > "$work/$name.code"
}

file_identity() {
  # Inode and size, read the same way on Linux and macOS.
  ls -di "$1" | awk '{print $1}'
  wc -c < "$1" | tr -d ' '
}

# Case 1: a regular file at the lock path.
lock="$work/file.lock"
printf '' > "$lock"
before="$(file_identity "$lock")"
run_gate_session "regular-file" "$lock" "0"
code="$(cat "$work/regular-file.code")"
if [ "$code" = "timeout" ]; then
  fail "regular file is refused" "the gate waited on a regular file for ${CASE_LIMIT_SECONDS}s instead of refusing it"
elif [ "$code" = "0" ]; then
  fail "regular file is refused" "the gate exited 0"
elif ! grep -q "host lock: $lock is a regular file, not a lock directory" "$work/regular-file.out"; then
  fail "regular file is refused" "no named refusal in the output: $(tr '\n' ' ' < "$work/regular-file.out")"
else
  pass "regular file is refused"
fi
if [ -f "$lock" ] && [ "$(file_identity "$lock")" = "$before" ]; then
  pass "regular file is left in place with the same inode and size"
else
  fail "regular file is left in place with the same inode and size" "the lock path changed or is gone"
fi
if grep -q "Host lock: taken" "$work/regular-file.out"; then
  fail "regular file is never taken" "the gate reported taking the lock"
else
  pass "regular file is never taken"
fi

# Case 2: a symbolic link at the lock path, pointing at a real directory.
mkdir -p "$work/elsewhere"
lock="$work/link.lock"
ln -s "$work/elsewhere" "$lock"
run_gate_session "symlink" "$lock" "0"
code="$(cat "$work/symlink.code")"
if [ "$code" != "timeout" ] && [ "$code" != "0" ] && grep -q "host lock: $lock is a symbolic link" "$work/symlink.out" \
    && [ -L "$lock" ] && [ -d "$work/elsewhere" ] && [ ! -e "$work/elsewhere/owner" ]; then
  pass "symbolic link is refused and left in place"
else
  fail "symbolic link is refused and left in place" "code=$code output: $(tr '\n' ' ' < "$work/symlink.out")"
fi

# Case 3: an absent lock path is taken as a directory and released on exit.
lock="$work/absent.lock"
run_gate_session "absent" "$lock" "0"
code="$(cat "$work/absent.code")"
if [ "$code" != "timeout" ] && grep -q "Host lock: taken ($lock)" "$work/absent.out" && grep -q "RESULT: FAIL (fetch)" "$work/absent.out"; then
  pass "absent lock is taken and the gate runs"
else
  fail "absent lock is taken and the gate runs" "code=$code output: $(tr '\n' ' ' < "$work/absent.out")"
fi
if [ ! -e "$lock" ]; then
  pass "a taken lock is released on exit"
else
  fail "a taken lock is released on exit" "the lock path still exists"
fi

# Case 4: a lock directory whose owner process is gone is taken over.
lock="$work/stale.lock"
mkdir "$lock"
sh -c 'exit 0' &
dead_pid=$!
wait "$dead_pid"
printf 'pid=%s\nutc=2000-01-01T00:00:00Z\n' "$dead_pid" > "$lock/owner"
run_gate_session "stale" "$lock" "0"
code="$(cat "$work/stale.code")"
if [ "$code" != "timeout" ] && grep -q "owner pid $dead_pid is gone; taking over" "$work/stale.out" \
    && grep -q "Host lock: taken ($lock)" "$work/stale.out" && [ ! -e "$lock" ]; then
  pass "a stale lock directory is taken over and released"
else
  fail "a stale lock directory is taken over and released" "code=$code output: $(tr '\n' ' ' < "$work/stale.out")"
fi

# Case 5: --lock-held with a regular file at the lock path.
lock="$work/held-file.lock"
printf 'not a lock\n' > "$lock"
before="$(file_identity "$lock")"
run_gate_session "held-file" "$lock" "1"
code="$(cat "$work/held-file.code")"
if [ "$code" != "timeout" ] && [ "$code" != "0" ] && grep -q "host lock: $lock is a regular file" "$work/held-file.out" \
    && [ "$(file_identity "$lock")" = "$before" ]; then
  pass "a caller-held regular file is refused and left in place"
else
  fail "a caller-held regular file is refused and left in place" "code=$code output: $(tr '\n' ' ' < "$work/held-file.out")"
fi

echo "Total: $((passed + failed))  Passed: $passed  Failed: $failed"
if [ "$failed" -ne 0 ]; then
  echo "RESULT: FAIL"
  exit 1
fi
echo "RESULT: PASS"
exit 0
