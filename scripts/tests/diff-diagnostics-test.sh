#!/usr/bin/env bash
set -euo pipefail

repoRoot=$(cd "$(dirname "$0")/../.." && pwd)
testRoot=$(mktemp -d)
trap 'rm -rf -- "$testRoot"' EXIT
sandbox="$testRoot/repo with spaces"
mkdir -p "$sandbox/scripts/lib" "$sandbox/tests/diff" "$testRoot/bin" "$testRoot/oracle"
for script in scripts/run-diff-tests.sh scripts/lib/dosbox.sh scripts/lib/diff-diagnostics.sh scripts/lib/diff-sidecar.sh; do
  tr -d '\r' < "$repoRoot/$script" > "$sandbox/$script"
done
# A one-second watchdog instead of two minutes, so the hanging oracle below is cheap.
sed -i 's/^\( *\)DOSBOX_TICKS=600$/\1DOSBOX_TICKS=5/' "$sandbox/scripts/lib/dosbox.sh"
grep -q '^ *DOSBOX_TICKS=5$' "$sandbox/scripts/lib/dosbox.sh" || { echo 'FAIL: could not shorten the watchdog' >&2; exit 1; }
. "$sandbox/scripts/lib/diff-diagnostics.sh"

work="$testRoot/guest"
capture="$testRoot/captured"
mkdir -p "$work"
printf 'FIRST source\r\n' > "$work/T.BAS"
printf 'output\r\n' > "$work/RESULT.TXT"
printf 'compiler diagnostic\r\n' > "$work/BCLOG.TXT"
printf 'NEVER_UPLOAD_BINARY' > "$work/TB.EXE"
printf 'NEVER_UPLOAD_SECRET' > "$work/SECRET.KEY"
ln -s "$work/SECRET.KEY" "$work/RT.BAS"
printf '[autoexec]\n' > "$testRoot/oracle.conf"
printf 'emulator diagnostic\n' > "$testRoot/oracle.conf.log"
diff_capture_failure "$capture" "$work" "$testRoot/oracle.conf"
cmp "$work/T.BAS" "$capture/T.BAS"
cmp "$work/RESULT.TXT" "$capture/RESULT.TXT"
cmp "$work/BCLOG.TXT" "$capture/BCLOG.TXT"
cmp "$testRoot/oracle.conf" "$capture/DOSBOX.CONF"
cmp "$testRoot/oracle.conf.log" "$capture/DOSBOX.LOG"
grep -q 'TB.EXE' "$capture/FILES.TXT"
[ ! -e "$capture/RT.BAS" ] || { echo 'FAIL: followed a guest symlink' >&2; exit 1; }
if grep -R -q 'NEVER_UPLOAD' "$capture"; then
  echo 'FAIL: diagnostics copied a binary or secret' >&2
  exit 1
fi

# A runaway emulator log is kept as its head and tail within the budget, not whole.
{ echo 'FIRST LOG LINE'; head -c 20000 /dev/zero | tr '\000' x; echo; echo 'LAST LOG LINE'; } > "$testRoot/big.log"
DIFF_LOG_LIMIT=4000 diff_capture_log "$testRoot/big.log" "$testRoot/big.capture"
[ "$(wc -c < "$testRoot/big.capture")" -le 4100 ] || { echo 'FAIL: a long log was not bounded' >&2; exit 1; }
head -1 "$testRoot/big.capture" | grep -q 'FIRST LOG LINE'
tail -1 "$testRoot/big.capture" | grep -q 'LAST LOG LINE'
grep -q 'bytes of this log cut' "$testRoot/big.capture"

# Exercise the real harness in an isolated repository. The first oracle exits
# without a sentinel; a later successful case overwrites the working directory.
cat > "$testRoot/bin/dotnet" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$DOTNET_LOG"
exit 0
STUB
cat > "$testRoot/bin/emulator" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
if [ "$1" = '--version' ]; then
  echo 'DOSBox-X version test fixture'
  exit 0
fi
conf="$2"
guest=$(sed -n 's/^mount c "\(.*\)"$/\1/p' "$conf")
if grep -q '^echo headless' "$conf"; then
  printf 'headless\r\n' > "$guest/PROBE.TXT"
  exit 0
fi
side=${guest##*/}
echo "$side $(head -c 40 "$guest/T.BAS" | tr -dc 'A-Z')" >> "$EMULATOR_LOG"
if [ "$side" = real ] && grep -q FLAKY "$guest/T.BAS"; then
  # Fails its first start only: the retry must recover it.
  if [ ! -f "$guest.flaky" ]; then
    touch "$guest.flaky"
    echo 'FLAKY first attempt diagnostic'
    exit 1
  fi
fi
if [ "$side" = real ] && grep -q HANG "$guest/T.BAS"; then
  # Compiles, then never returns to DOS: only the watchdog ends it.
  printf 'MZ' > "$guest/T.EXE"
  echo 'HANG oracle stuck in its IDE'
  exec sleep 60
fi
if [ "$side" = ours ] && grep -q OURSBAD "$guest/T.BAS"; then
  echo 'OURSBAD our program wrote nothing'
  printf 'ok\r\n' > "$guest/DONE.TXT"
  exit 0
fi
if grep -q FIRST "$guest/T.BAS"; then
  echo 'FIRST emulator stdout diagnostic'
  echo 'FIRST emulator stderr diagnostic' >&2
  exit 1
fi
if grep -q MISSING "$guest/T.BAS"; then
  echo 'MISSING oracle returned without output'
  printf 'ok\r\n' > "$guest/DONE.TXT"
  exit 0
fi
echo 'SECOND emulator diagnostic'
printf 'next case\r\n' > "$guest/RESULT.TXT"
printf 'ok\r\n' > "$guest/DONE.TXT"
STUB
chmod +x "$testRoot/bin/dotnet" "$testRoot/bin/emulator"
printf 'NEVER_UPLOAD_COMPILER' > "$testRoot/oracle/PBC.EXE"
printf "PRINT \"FIRST\"\n" > "$sandbox/tests/diff/FIRST.BAS"
printf "PRINT \"MISSING\"\n" > "$sandbox/tests/diff/MISSING.BAS"
printf "PRINT \"SECOND\"\n" > "$sandbox/tests/diff/SECOND.BAS"
printf "PRINT \"FLAKY\"\n" > "$sandbox/tests/diff/FLAKY.BAS"
printf "PRINT \"HANG\"\n" > "$sandbox/tests/diff/HANG.BAS"
cp "$repoRoot/tests/diff/O0020.BAS" "$repoRoot/tests/diff/O0020.diff" "$sandbox/tests/diff/"
run_harness() { # $1 = log file; prints the harness exit status
  local status=0
  PATH="$testRoot/bin:$PATH" DOSBOX_EXE="$testRoot/bin/emulator" EMULATOR_LOG="$testRoot/emulator.log" \
    PB35_DIR="$testRoot/oracle" PB_TOOLCHAIN_KEY='' RT=0 DOTNET_LOG="$testRoot/dotnet.log" \
    bash "$sandbox/scripts/run-diff-tests.sh" > "$1" 2>&1 || status=$?
  echo "$status"
}
expect() { grep -q -- "$1" "$2" || { echo "FAIL: '$1' missing from $2" >&2; cat "$2" >&2; exit 1; }; }
reject() { ! grep -q -- "$1" "$2" || { echo "FAIL: unexpected '$1' in $2" >&2; cat "$2" >&2; exit 1; }; }

# Only oracle-side problems: every one is an infrastructure error (exit 2), none a mismatch.
status=$(run_harness "$testRoot/harness.log")
[ "$status" -eq 2 ] || { echo "FAIL: expected infrastructure-only status 2, got $status" >&2; cat "$testRoot/harness.log" >&2; exit 1; }
reject '^FAIL ' "$testRoot/harness.log"
for dialect in pb35 pb36; do
  for name in FIRST MISSING HANG; do
    expect "^INFRA $dialect/$name (real PBC produced no RESULT.TXT in 3 attempt(s)" "$testRoot/harness.log"
    [ "$(grep -c "^RETRY $dialect/$name " "$testRoot/harness.log")" -eq 2 ] \
      || { echo "FAIL: $dialect/$name was not retried exactly twice" >&2; exit 1; }
  done
  expect "^INFRA $dialect/HANG .*last: watchdog killed DOSBox after 1 s; T.EXE was built" "$testRoot/harness.log"
  expect "^INFRA $dialect/MISSING .*last: DOSBox exited without RESULT.TXT - infrastructure error" "$testRoot/harness.log"
  # A retry that recovers is a pass; the failed attempt's log is still kept.
  [ "$(grep -c "^RETRY $dialect/FLAKY " "$testRoot/harness.log")" -eq 1 ] \
    || { echo "FAIL: $dialect/FLAKY was not retried exactly once" >&2; exit 1; }
  expect "^PASS  $dialect/FLAKY " "$testRoot/harness.log"
  mapfile -t flaky < <(find "$sandbox/build/diff-failures" -path "*/$dialect/FLAKY/oracle/DOSBOX.attempt1.LOG")
  [ "${#flaky[@]}" -eq 1 ] && grep -q 'FLAKY first attempt diagnostic' "${flaky[0]}" \
    || { echo "FAIL: lost the failed $dialect/FLAKY attempt's log" >&2; exit 1; }
  for attempt in 1 2 3; do
    mapfile -t logs < <(find "$sandbox/build/diff-failures" -path "*/$dialect/HANG/oracle/DOSBOX.attempt$attempt.LOG")
    [ "${#logs[@]}" -eq 1 ] && grep -q 'HANG oracle stuck' "${logs[0]}" \
      || { echo "FAIL: missing $dialect/HANG attempt $attempt log" >&2; exit 1; }
  done
done
expect '^INFRA 6 program(s) not compared' "$testRoot/harness.log"
grep -q 'PASS  pb35/SECOND' "$testRoot/harness.log"
grep -q 'PASS  pb36/SECOND' "$testRoot/harness.log"
for dialect in pb35 pb36; do
  grep -q "PASS  $dialect/O0020.off" "$testRoot/harness.log"
  grep -q "PASS  $dialect/O0020.speed" "$testRoot/harness.log"
  grep -q -- "--no-optimize build/diff/$dialect/ours/T.BAS" "$testRoot/dotnet.log"
  grep -q -- "--optimize -OZF build/diff/$dialect/ours/T.BAS" "$testRoot/dotnet.log"
done
for dialect in pb35 pb36; do
  mapfile -t captures < <(find "$sandbox/build/diff-failures" -path "*/$dialect/FIRST/oracle/DOSBOX.LOG")
  [ "${#captures[@]}" -eq 1 ] || { echo "FAIL: missing $dialect failure evidence" >&2; exit 1; }
  grep -q 'FIRST emulator stdout diagnostic' "${captures[0]}"
  grep -q 'FIRST emulator stderr diagnostic' "${captures[0]}"
  grep -q FIRST "$(dirname "${captures[0]}")/T.BAS"
  mapfile -t completed < <(find "$sandbox/build/diff-failures" -path "*/$dialect/MISSING/oracle/DONE.TXT")
  [ "${#completed[@]}" -eq 1 ] || { echo "FAIL: lost completed $dialect oracle failure" >&2; exit 1; }
  grep -q MISSING "$(dirname "${completed[0]}")/T.BAS"
done
if grep -R -q 'NEVER_UPLOAD' "$sandbox/build/diff-failures"; then
  echo 'FAIL: harness diagnostics copied the oracle executable' >&2
  exit 1
fi

# Our side is never retried: an EXE of ours that writes nothing fails at once, as a
# FAIL, and outranks an infrastructure error in the exit status.
rm -f "$sandbox/tests/diff/"*
printf "PRINT \"OURSBAD\"\n" > "$sandbox/tests/diff/OURSBAD.BAS"
printf "PRINT \"MISSING\"\n" > "$sandbox/tests/diff/MISSING.BAS"
# An IDE oracle driven by autotype gets a fixed cycle count; a command-line oracle keeps max.
mkdir -p "$sandbox/tests/diff/ide" "$sandbox/tools/ide"
printf 'autotype -w 2 -p 0.5 f10 c\nIDE.EXE T.BAS\n' > "$sandbox/tests/diff/ide/oracle.conf"
printf "PRINT \"IDE\"\n" > "$sandbox/tests/diff/ide/IDE.BAS"
: > "$testRoot/emulator.log"
status=$(run_harness "$testRoot/harness2.log")
[ "$status" -eq 1 ] || { echo "FAIL: expected mismatch status 1, got $status" >&2; cat "$testRoot/harness2.log" >&2; exit 1; }
for dialect in pb35 pb36; do
  expect "^FAIL  $dialect/OURSBAD (our EXE produced no RESULT.TXT)" "$testRoot/harness2.log"
  expect "^INFRA $dialect/MISSING " "$testRoot/harness2.log"
done
reject 'RETRY [a-z0-9]*/OURSBAD' "$testRoot/harness2.log"
expect '^PASS  ide/IDE ' "$testRoot/harness2.log"
expect '^cycles=fixed 30000$' "$sandbox/build/diff/ide/real.conf"
expect '^cycles=max$' "$sandbox/build/diff/pb35/real.conf"
expect '^cycles=max$' "$sandbox/build/diff/ide/ours.conf"
[ "$(grep -c '^ours .*OURSBAD' "$testRoot/emulator.log")" -eq 2 ] \
  || { echo "FAIL: our side of OURSBAD did not run exactly once per battery" >&2; exit 1; }
[ "$(grep -c '^real .*OURSBAD' "$testRoot/emulator.log")" -eq 2 ] \
  || { echo "FAIL: the oracle side of OURSBAD was retried" >&2; exit 1; }
if grep -R -q 'NEVER_UPLOAD' "$sandbox/build/diff-failures"; then
  echo 'FAIL: harness diagnostics copied the oracle executable' >&2
  exit 1
fi
echo 'PASS: failure evidence survives later cases without binaries or secrets'
echo 'PASS: a silent oracle is retried, then reported as INFRA; our side is never retried'
