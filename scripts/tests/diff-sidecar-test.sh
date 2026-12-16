#!/usr/bin/env bash
# Exercises the differential sidecars (scripts/lib/diff-sidecar.sh) in the real
# harness, with a stub compiler and a stub emulator instead of DOSBox.
set -euo pipefail

repoRoot=$(cd "$(dirname "$0")/../.." && pwd)
testRoot=$(mktemp -d)
trap 'rm -rf -- "$testRoot"' EXIT
check() { # $1 = description, $2.. = command
  local what="$1"; shift
  "$@" || { echo "FAIL: $what" >&2; exit 1; }
}
refute() { # $1 = description, $2.. = command that must fail
  local what="$1"; shift
  ! "$@" || { echo "FAIL: $what" >&2; exit 1; }
}

sandbox="$testRoot/repo"
mkdir -p "$sandbox/scripts/lib" "$sandbox/tests/diff/gw" "$sandbox/tests/diff/qb45" "$testRoot/bin"
for script in scripts/run-diff-tests.sh scripts/lib/dosbox.sh scripts/lib/diff-diagnostics.sh scripts/lib/diff-sidecar.sh; do
  tr -d '\r' < "$repoRoot/$script" > "$sandbox/$script"
done

# --- the reader on its own ---------------------------------------------------
. "$sandbox/scripts/lib/diff-sidecar.sh"
cd "$sandbox"
printf '10 PRINT 1\r\n20 END\r\n' > tests/diff/MODES.BAS
printf '# comment\r\n\r\nmodes:  default off   speed \r\nbatteries: all pb20 !qb45\r\n' > tests/diff/MODES.diff
printf 'PRINT 1\r\n' > tests/diff/PLAIN.BAS
printf 'PRINT 2\r\n' > tests/diff/PB35ONLY.BAS
printf 'batteries: !pb36\n' > tests/diff/PB35ONLY.diff
check '!pb36 excludes the compatibility lane' diff_sidecar_excludes_pb36 tests/diff/PB35ONLY.BAS
refute 'no sidecar retains the compatibility lane' diff_sidecar_excludes_pb36 tests/diff/PLAIN.BAS
check 'modes are read CRLF-tolerant' [ "$(diff_sidecar_modes tests/diff/MODES.BAS | tr '\n' ' ')" = 'default off speed ' ]
check 'a program without sidecar has one default mode' [ "$(diff_sidecar_modes tests/diff/PLAIN.BAS)" = default ]
check 'compare defaults to text' [ "$(diff_sidecar_compare tests/diff/MODES.BAS)" = text ]
check 'speed maps to two switches' [ "$(diff_mode_flags speed | tr '\n' ' ')" = '--optimize -OZF ' ]
check 'default adds no switch' [ -z "$(diff_mode_flags default)" ]
check 'all includes a battery directory' diff_sidecar_in_battery tests/diff/MODES.BAS gw
refute '!qb45 excludes it again' diff_sidecar_in_battery tests/diff/MODES.BAS qb45
refute 'all does not include a dialect without directory' diff_sidecar_in_battery tests/diff/PLAIN.BAS pb20
check 'a named dialect without directory is included' diff_sidecar_in_battery tests/diff/MODES.BAS pb20
refute 'no sidecar joins no battery' diff_sidecar_in_battery tests/diff/PLAIN.BAS gw
check 'extra dialects are the named ones without directory' \
  [ "$(diff_sidecar_extra_dialects tests/diff/MODES.BAS tests/diff/PLAIN.BAS)" = pb20 ]

printf '10 PRINT "END"\r\n20 END\r\n\r\n' > "$testRoot/end.bas"
diff_interpreter_source "$testRoot/end.bas" "$testRoot/out.bas"
check 'a final <n> END becomes SYSTEM, CRLF kept' \
  [ "$(od -An -c "$testRoot/out.bas" | tr -d ' \n')" = '10PRINT"END"\r\n20SYSTEM\r\n\r\n' ]
printf '10 END\r\n20 RETURN\r\n' > "$testRoot/ret.bas"
diff_interpreter_source "$testRoot/ret.bas" "$testRoot/out.bas"
check 'an END that is not last stays' cmp -s "$testRoot/ret.bas" "$testRoot/out.bas"
printf '10 PRINT 1: END\n' > "$testRoot/stmt.bas"
diff_interpreter_source "$testRoot/stmt.bas" "$testRoot/out.bas"
check 'END after other statements stays' cmp -s "$testRoot/stmt.bas" "$testRoot/out.bas"

check 'valid sidecars report nothing' [ -z "$(diff_sidecar_problems tests/diff)" ]
printf 'modes: off fast\nbatteries: gw\ncompare: exact\nmodes: on\nwhatever\nflavour: x\n' > tests/diff/gw/BAD.diff
printf 'modes: on\n' > tests/diff/ORPHAN.diff
problems=$(diff_sidecar_problems tests/diff)
for expected in "unknown mode 'fast'" 'batteries applies to root' "unknown compare 'exact'" \
    "duplicate key 'modes'" "not a 'key: value' line" "unknown key 'flavour'" 'no program ORPHAN.BAS'; do
  check "problem reported: $expected" grep -qF "$expected" <<< "$problems"
done
rm tests/diff/gw/BAD.diff tests/diff/ORPHAN.diff

# --- the harness end to end --------------------------------------------------
cat > "$testRoot/bin/dotnet" <<STUB
#!/usr/bin/env bash
echo "\$*" >> "$testRoot/compiles.log"
STUB
# The emulator "runs" a program by copying its source to RESULT.TXT. An
# interpreter given a program ending in END never returns, like GW-BASIC.
# CRLOSS programs lose their CRs on our side only.
cat > "$testRoot/bin/emulator" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
[ "$1" = '--version' ] && { echo 'DOSBox-X version test fixture'; exit 0; }
conf="$2"
guest=$(sed -n 's/^mount c "\(.*\)"$/\1/p' "$conf")
if grep -q '^echo headless' "$conf"; then
  printf 'headless\r\n' > "$guest/PROBE.TXT"
  exit 0
fi
if grep -q '^GWBASIC' "$conf" && tr -d '\r' < "$guest/T.BAS" | grep -v '^$' | tail -1 | grep -qE '^[0-9]+ END$'; then
  exit 1
fi
if grep -q CRLOSS "$guest/T.BAS" && [ "$(basename "$guest")" = ours ]; then
  tr -d '\r' < "$guest/T.BAS" > "$guest/RESULT.TXT"
else
  cp "$guest/T.BAS" "$guest/RESULT.TXT"
fi
printf 'ok\r\n' > "$guest/DONE.TXT"
STUB
chmod +x "$testRoot/bin/dotnet" "$testRoot/bin/emulator"
for oracle in pb35 gw qb45 pb20; do mkdir -p "$testRoot/oracle/$oracle"; done
printf 'MZ\0\0\0\0\0\0' > "$testRoot/oracle/pb35/PBC.EXE"
printf 'MZ\0\0\0\0\0\0' > "$testRoot/oracle/pb20/PBC.EXE"
printf 'GWBASIC.EXE' > "$testRoot/oracle/gw/GWBASIC.EXE"
printf 'BC.EXE' > "$testRoot/oracle/qb45/BC.EXE"
printf 'GWBASIC T.BAS\r\n' > tests/diff/gw/oracle.interpreter
printf 'BC T.BAS\r\n' > tests/diff/qb45/oracle.conf
printf '10 PRINT 2\r\n20 SYSTEM\r\n' > tests/diff/gw/OWN.BAS
printf 'PRINT 3\r\n' > tests/diff/qb45/QBOWN.BAS

harness() { # $1 = log
  local status=0
  PATH="$testRoot/bin:$PATH" DOSBOX_EXE="$testRoot/bin/emulator" DOSBOX_TICKS=20 \
    PB35_DIR="$testRoot/oracle/pb35" PB20_DIR="$testRoot/oracle/pb20" \
    GW_DIR="$testRoot/oracle/gw" QB45_DIR="$testRoot/oracle/qb45" PB_TOOLCHAIN_KEY='' \
    bash scripts/run-diff-tests.sh > "$1" 2>&1 || status=$?
  return $status
}
log="$testRoot/harness.log"
harness "$log" || { cat "$log" >&2; echo 'FAIL: harness passes' >&2; exit 1; }
for line in 'PASS  pb35/PLAIN (identical' 'PASS  pb35/MODES (identical' 'PASS  pb35/MODES.off (identical' \
    'PASS  pb35/MODES.speed (identical' 'PASS  pb36/MODES.off (identical' 'PASS  gw/OWN (identical' \
    'PASS  gw/MODES.speed (identical' 'PASS  qb45/QBOWN (identical' 'PASS  pb20/MODES.off (identical' \
    'PASS  gw/MODES (round-trip' 'PASS  pb35/PB35ONLY (identical' \
    'SKIP  pb36/PB35ONLY (intentional dialect difference)'; do
  check "log has: $line" grep -qF "$line" "$log"
done
for line in 'pb35/PLAIN.' 'gw/PLAIN' 'qb45/MODES' 'pb20/PLAIN' 'PASS  pb36/PB35ONLY'; do
  refute "log lacks: $line" grep -qF "$line" "$log"
done
check 'one round-trip lane per program and battery' [ "$(grep -cF 'pb35/MODES (round-trip' "$log")" = 1 ]
check 'off compiles with --no-optimize' grep -qE -- '--dialect pb36 --no-optimize .*/pb36/ours/T.BAS' "$testRoot/compiles.log"
check 'speed compiles with --optimize -OZF' grep -qE -- '--dialect gw --optimize -OZF .*/gw/ours/T.BAS' "$testRoot/compiles.log"
check 'the default lane adds no optimizer switch' grep -qF -- '-- build/diff/pb35/ours/T.BAS -O' "$testRoot/compiles.log"
check 'the interpreter ran SYSTEM' grep -q '^20 SYSTEM' build/diff/gw/real/T.BAS
check 'our side compiled the same adapted source' cmp -s build/diff/gw/real/T.BAS build/diff/gw/ours/T.BAS
check 'compiler batteries keep END' grep -q '^20 END' build/diff/pb20/ours/T.BAS

# Raw-byte comparison catches what the text comparison forgives.
printf 'PRINT "CRLOSS"\r\n' > tests/diff/CRTEXT.BAS
printf 'PRINT "CRLOSS"\r\n' > tests/diff/CRBYTES.BAS
printf 'compare: bytes\r\n' > tests/diff/CRBYTES.diff
refute 'a byte difference fails the harness' harness "$log"
check 'text comparison ignores CR' grep -qF 'PASS  pb35/CRTEXT (identical' "$log"
check 'byte comparison reports CR' grep -qF 'FAIL  pb35/CRBYTES (file bytes differ' "$log"

# A sidecar typo stops the run instead of dropping lanes.
printf 'mode: off\n' > tests/diff/CRTEXT.diff
refute 'a bad sidecar fails the harness' harness "$log"
check 'the bad sidecar is named' grep -qF "::error::tests/diff/CRTEXT.diff: unknown key 'mode'" "$log"

echo 'PASS: sidecars select modes, comparison and batteries; END becomes SYSTEM for interpreters'
