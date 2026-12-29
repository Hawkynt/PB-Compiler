#!/usr/bin/env bash
# =============================================================================
# run-diff-tests.sh - differential testing against the genuine PowerBASIC
# compilers (and, eventually, other DOS-era BASIC dialects).
# =============================================================================
# Every tests/diff/*.BAS is compiled twice - once with the original PBC.EXE
# (inside DOSBox) and once with our pbc (on the host) - and executed under
# DOSBox. The programs write all observable results to RESULT.TXT (PB's PRINT
# goes straight to video memory, so stdout capture is useless with the real
# compiler); the two RESULT.TXT files must match byte for byte (CRLF aside).
#
# Dialect batteries: tests/diff/<dialect>/*.BAS (e.g. tests/diff/pb30/) are
# compiled with `pbc --dialect <dialect>` on our side and with the matching
# oracle compiler from tools/<dialect>/PBC.EXE (override via PB30_DIR etc.).
# Batteries whose oracle binary is absent are SKIPPED - drop the proprietary
# compiler into tools/<dialect>/ and they activate automatically. So are those
# whose oracle is present but CANNOT RUN here, with the reason named: a staged
# executable that is still SZDD-compressed or is an OS/2 binary, or a command
# template needing a DOSBox command this emulator lacks (autotype). Such a
# battery produces no RESULT.TXT at all, and reporting that as a failure makes
# a missing toolchain indistinguishable from the fidelity divergence this
# harness exists to catch. A FAIL now always means the oracle ran and disagreed.
# An oracle that should run but leaves no RESULT.TXT is retried (ORACLE_ATTEMPTS,
# default 3) and then reported as INFRA - an infrastructure error, nothing was
# compared - with every attempt's DOSBox log under build/diff-failures.
# Exit status: 0 all compared programs passed, 1 a FAIL or setup error, 2 INFRA only.
#
# DIFF_SHARD=k/n (e.g. 2/4) runs only every n-th program of each battery, starting at the k-th.
#
# Per-program options live in an optional sidecar <NAME>.diff next to <NAME>.BAS,
# never in this script (format: scripts/lib/diff-sidecar.sh):
#
#   modes: off on       our side once per optimizer mode (default|off|on|speed),
#                       every lane against the same oracle RESULT.TXT, reported
#                       as <NAME>.<mode>; without the key one default lane
#   compare: bytes      direct lanes compare raw RESULT.TXT bytes (default text)
#   batteries: all !gw  a root program also runs in these dialect batteries
#                      !pb36 excludes an intentional pb36 semantic difference
#
# Interpreter batteries (oracle.interpreter) need SYSTEM to return to DOS: a
# program whose last non-blank line is `<n> END` runs as `<n> SYSTEM` there, on
# both sides, with no sidecar entry. Never add `$name` special cases here.
#
# WHICH EMULATOR MATTERS, and a score is meaningless without naming one. Measured
# 2026-08-07, before the PDS batteries were staged:
#
#   vanilla DOSBox 0.74-3   472 pass /  8 fail / 5 skip
#   dosbox-staging 0.82     496 pass /  0 fail / 2 skip
#
# for two unrelated reasons. pb21, tb10 and tb11 have no command-line compiler at
# all - only an IDE - so their oracles drive the menus with autotype, a command
# only staging and DOSBox-X have; vanilla skips those 16 tests. And the 8 qb40 /
# qb45 "failures" are not ours: they are LOG and EXP results a digit off in the
# EMULATOR's x87, and they pass on staging. Vanilla is ~4x faster and still fine
# for a quick check - just do not read its 8 failures as a fidelity gap.
# CI uses headless DOSBox-X for full-precision comparisons and makes this lane
# required. MBFABS also proves the distinction through raw MBF64 bytes: classic
# DOSBox loses the same low bits in direct and BASIC-round-trip executables.
#
# Staging needs an X server (see scripts/lib/dosbox.sh); DOSBOX_EXE is still all a
# caller sets. Those 2 remaining skips were pds70 and pds71, and BOTH NOW RUN: the
# recorded reason (an SZDD-compressed and an OS/2 binary) was wrong in both halves
# - the PDS 7.x tools are bound executables whose DOS half is a real program, and
# the staged copies were corrupt rather than the wrong build. See tools/README.md.
#
# The proprietary toolchains are NOT in the repo: place PBC.EXE 3.50 in
# tools/pb35/ (or point PB35_DIR at it). Without it this harness SKIPS with
# exit 0.
set -euo pipefail
cd "$(dirname "$0")/.."

# shellcheck source=scripts/lib/dosbox.sh
. "$(dirname "$0")/lib/dosbox.sh"
. "$(dirname "$0")/lib/diff-diagnostics.sh"
. "$(dirname "$0")/lib/diff-sidecar.sh"

# A sidecar typo must not silently drop the lanes it asked for.
sidecarProblems=$(diff_sidecar_problems tests/diff)
if [ -n "$sidecarProblems" ]; then
  echo "$sidecarProblems" | sed 's/^/::error::/'
  exit 1
fi

DOSBOX="${DOSBOX_EXE:-}"
if [ -z "$DOSBOX" ]; then
  for candidate in dosbox-staging dosbox; do
    command -v "$candidate" >/dev/null && DOSBOX=$candidate && break
  done
fi
if [ -z "$DOSBOX" ]; then
  found=$(find tools/dosbox -iname "dosbox*.exe" 2>/dev/null | head -1 || true)
  [ -n "$found" ] && DOSBOX=$found
fi
[ -n "$DOSBOX" ] || { echo "::error::no DOSBox found (set DOSBOX_EXE)"; exit 1; }

echo "building compiler ..."
dotnet build pbc -c Release -v q --nologo
PBC_OURS="dotnet run --project pbc -c Release --no-build --"

# Decrypt any AES-packed oracle toolchains into their tools/<dialect>/ slots.
# The proprietary binaries never live in the repo - only tools/<dialect>-toolchain.tar.enc
# is tracked; PB_TOOLCHAIN_KEY (a CI secret / local env var) unlocks them. A slot
# already populated on disk (a local install) wins and is left untouched.
if [ -n "${PB_TOOLCHAIN_KEY:-}" ]; then
  for enc in tools/*-toolchain.tar.enc; do
    [ -e "$enc" ] || continue
    dialect=$(basename "$enc"); dialect="${dialect%-toolchain.tar.enc}"
    slot="tools/$dialect"
    [ -d "$slot" ] && [ -n "$(ls -A "$slot" 2>/dev/null)" ] && continue
    mkdir -p "$slot"
    if openssl enc -d -aes-256-cbc -pbkdf2 -in "$enc" -pass env:PB_TOOLCHAIN_KEY 2>/dev/null | tar xz -C "$slot" 2>/dev/null; then
      echo "unpacked oracle toolchain: $dialect"
    else
      echo "::warning::could not decrypt $enc (wrong PB_TOOLCHAIN_KEY?) - $dialect battery will skip"
      rmdir "$slot" 2>/dev/null || true
    fi
  done
fi

run_dosbox() { # $1 = conf file, $2 = sentinel dir
  rm -f "$2/DONE.TXT"
  local conf
  conf=$(dosbox_conf_path "$1")
  # shellcheck disable=SC2086  # DOSBOX_PREFIX is a command prefix and must split
  setsid $DOSBOX_PREFIX "$DOSBOX" -conf "$conf" > "${1}.log" 2>&1 &
  local pid=$!
  for _ in $(seq 1 "${DOSBOX_TICKS:-600}"); do
    { [ -f "$2/DONE.TXT" ] || ! kill -0 "$pid" 2>/dev/null; } && break
    sleep 0.2
  done
  DOSBOX_WATCHDOG=
  if kill -0 "$pid" 2>/dev/null; then
    sleep 0.3
    [ -f "$2/DONE.TXT" ] || DOSBOX_WATCHDOG=1   # still running without its sentinel: killed, not finished
    dosbox_kill "$pid"
    wait "$pid" 2>/dev/null || true
  fi
  [ -f "$2/DONE.TXT" ]
}

winpath() { cd "$1" && { pwd -W 2>/dev/null || pwd; }; }

# --- can the configured oracle actually run in THIS emulator? ----------------
# A battery whose oracle cannot start writes no RESULT.TXT, and counting that as
# a failure makes it indistinguishable from a real fidelity divergence - the one
# thing this harness exists to detect. Both causes seen so far are decidable up
# front, so they SKIP with the reason named, the same contract as a missing
# toolchain. What is NOT pre-checked stays a failure: an oracle that runs and
# rejects the program is a genuine result.
DOSBOX_FLAVOR=$("$DOSBOX" --version 2>&1 | tr -d '\r' | grep -im1 version || echo "unknown DOSBox")

dosbox_detect_prefix

u16_at() { od -An -tu2 -j "$2" -N 2 "$1" 2>/dev/null | tr -d ' \n'; }
u8_at()  { od -An -tu1 -j "$2" -N 1 "$1" 2>/dev/null | tr -d ' \n'; }

# Why one staged oracle executable cannot run, or nothing when it can. Two cases
# occur in practice: Microsoft's SZDD compression exactly as shipped on the
# distribution disks (DOSBox HANGS trying to execute one, so the whole battery
# stalls until the watchdog kills it), and OS/2 New Executables, whose MZ stub
# makes them look runnable to any check that only reads the first two bytes.
# Every path returns 0: the answer is the text on stdout, not the status. A
# non-zero return here would abort the whole run under `set -e`, because the
# caller reads it with a plain assignment.
exe_blocker() { # $1 = path to an oracle executable
  local f="$1" magic lfanew
  magic=$(od -An -tx1 -N 8 "$f" 2>/dev/null | tr -d ' \n')
  if [ "$magic" = "535a2088f02733d1" ]; then
    echo "$(basename "$f") is still SZDD-compressed (scripts/expand-szdd.py)"
    return 0
  fi
  if [ "${magic:0:4}" != "4d5a" ]; then
    echo "$(basename "$f") is not a DOS executable"
    return 0
  fi
  lfanew=$(u16_at "$f" 60)
  case "$lfanew" in ''|*[!0-9]*) return 0;; esac
  [ "$lfanew" -gt 0 ] || return 0
  [ "$(od -An -c -j "$lfanew" -N 2 "$f" 2>/dev/null | tr -d ' \n')" = "NE" ] || return 0
  [ "$(u8_at "$f" $((lfanew + 54)))" = "1" ] || return 0
  # An NE header does NOT mean "cannot run under DOS". The PDS 7.x tools are BOUND
  # executables - one file holding both builds, the MZ part being the entire DOS
  # program - and BC.EXE 7.10 carries a 13.6 KB stub with the compiler's banner in it
  # and runs under DOS perfectly well. A genuinely OS/2-only image has a stub of a few
  # hundred bytes whose only job is to print a complaint, so the stub's SIZE is what
  # separates them. Searching for that complaint does not work: the correct BC.EXE
  # contains the string too, in its OS/2 half.
  local pages last stub
  pages=$(u16_at "$f" 4); last=$(u16_at "$f" 2)
  case "$pages$last" in ''|*[!0-9]*) return 0;; esac
  stub=$(( pages > 0 ? (pages - 1) * 512 + last : 0 ))
  [ "$stub" -ge 4096 ] && return 0            # bound: the DOS stub is a real program
  echo "$(basename "$f") can only run under OS/2 (DOS stub is $stub bytes)"
  return 0
}

# Oracle executables a command template names, resolved from the D: mount.
conf_exes() { # $1 = conf file, $2 = oracle dir
  local tok p
  for tok in $(tr -d '\r' < "$1" | grep -oiE '[A-Za-z]:\\[^ >]*\.EXE' || true); do
    case "$tok" in [Cc]:*) continue;; esac
    p="$2/$(echo "${tok#??}" | tr '\\' '/')"
    [ -f "$p" ] && echo "$p"
  done
}

# Why a whole battery cannot run here, or nothing when it can.
battery_blocker() { # $1 = tests/diff/<dialect>, $2 = oracle dir
  local tpl exe why
  for tpl in "$1/oracle.conf" "$1/oracle.interpreter"; do
    [ -f "$tpl" ] || continue
    # A DOSBox shell command the emulator does not implement is silently rejected
    # and the IDE it was meant to drive never compiles anything. autotype is
    # DOSBox-X / dosbox-staging only.
    if grep -qiw autotype "$tpl" 2>/dev/null; then
      # "DOSBox-X version ..." / "dosbox-staging, version ...". Match the hyphen:
      # plain vanilla announces itself as "DOSBox version", which ends in an x and
      # slips through any looser pattern.
      case "$DOSBOX_FLAVOR" in
        *DOSBox-X*|*dosbox-x*|*staging*) ;;
        *) echo "needs the 'autotype' command, absent from $DOSBOX_FLAVOR"; return;;
      esac
    fi
    for exe in $(conf_exes "$tpl" "$2"); do
      why=$(exe_blocker "$exe")
      [ -n "$why" ] && { echo "$why"; return; }
    done
  done
  [ -f "$2/PBC.EXE" ] && { why=$(exe_blocker "$2/PBC.EXE"); [ -n "$why" ] && echo "$why"; }
  return 0
}

fail=0 infra=0
mkdir -p build/diff-failures
diagnosticsRoot=$(mktemp -d "$PWD/build/diff-failures/run.XXXXXX")

run_battery() { # $1 = oracle dir, $2 = dialect flag ("" = default pb35), $3.. = test files
  local oracle="$1" dialect="$2"
  shift 2
  local label="${dialect:-pb35}"

  # DIFF_SHARD=k/n runs every n-th program of the battery, from the k-th on, so n runners share
  # each battery; CI sets it per oracle job. Unset, the whole battery runs.
  if [ -n "${DIFF_SHARD:-}" ]; then
    local shardIndex=${DIFF_SHARD%/*} shardCount=${DIFF_SHARD#*/} position=0 mine=() file
    for file in "$@"; do
      (( position++ % shardCount == shardIndex - 1 )) && mine+=( "$file" )
    done
    [ ${#mine[@]} -gt 0 ] || return 0
    set -- "${mine[@]}"
  fi

  # Non-PBC oracles (QB/PDS/TB/...) describe their compile step in
  # tests/diff/<dialect>/oracle.conf: plain DOS commands that turn C:\T.BAS
  # into C:\T.EXE, with the oracle toolchain mounted read-only as D:.
  # Without such a template the classic PBC.EXE invocation is used.
  #
  # Interpreter oracles (GW-BASIC / BASICA / QBasic) ship no compiler: their
  # tests/diff/<dialect>/oracle.interpreter holds the DOS commands that run the
  # interpreter on C:\T.BAS (the program itself writes RESULT.TXT and ends with
  # SYSTEM, or with a final <n> END the harness turns into SYSTEM). There is no
  # T.EXE on the real side - the interpreter IS the run.
  local template="" interp=""
  if [ -n "$dialect" ]; then
    [ -f "tests/diff/$dialect/oracle.interpreter" ] && interp="tests/diff/$dialect/oracle.interpreter"
    [ -z "$interp" ] && [ -f "tests/diff/$dialect/oracle.conf" ] && template="tests/diff/$dialect/oracle.conf"
  fi

  rm -rf "build/diff/$label" && mkdir -p "build/diff/$label/real" "build/diff/$label/ours"

  # An oracle driven through its IDE by autotype runs on a FIXED, modest cycle count. autotype
  # types on the host's clock, the IDE advances on the emulated one. cycles=max fills every
  # emulated millisecond with as much work as the host allows, so on a busy host the emulated
  # clock falls behind the host's: the keys arrive while the IDE is still loading or compiling,
  # it swallows them and never returns to DOS. A fixed 30000 cycles leaves each millisecond
  # light enough to keep pace. Measured with pb21/DIFF01 on a CPU shared with one busy loop:
  # cycles=max wrote no RESULT.TXT in 3 of 3 runs, fixed 30000 passed 4 of 4, and 3 of 3 with
  # three busy loops. It narrows the race rather than closing it - a host slow enough still
  # loses keys, which the retry below absorbs.
  local oracleCycles=max tpl
  for tpl in "$template" "$interp"; do
    [ -n "$tpl" ] && grep -qiw autotype "$tpl" && oracleCycles="fixed ${ORACLE_AUTOTYPE_CYCLES:-30000}"
  done
  [ -z "$template" ] && [ -z "$interp" ] && cp "$oracle/PBC.EXE" "build/diff/$label/real/"

  # O0106 uses one common source across dialects; interpreter oracles need SYSTEM
  # to return to the DOS shell rather than stopping at the BASIC prompt.
  # A checkout without the fixture (e.g. a harness sandbox) runs only its own programs.
  local traceFixture="$PWD/tests/oracles/trace-formation.bas"
  if [ -f "$traceFixture" ]; then
    if [ -n "$interp" ]; then
      sed 's/^120 END$/120 SYSTEM/' "$traceFixture" > "build/diff/$label/trace-formation.bas"
      traceFixture="$PWD/build/diff/$label/trace-formation.bas"
    fi
    set -- "$@" "$traceFixture"
  fi

  local t name
  for t in "$@"; do
    name=$(basename "$t"); name="${name%.*}"

    # --- genuine oracle: compile AND run inside DOSBox ----------------------
    if [ -n "$interp" ]; then
      diff_interpreter_source "$t" "build/diff/$label/real/T.BAS"   # a final <n> END becomes <n> SYSTEM
    else
      cp "$t" "build/diff/$label/real/T.BAS"
    fi
    rm -f "build/diff/$label/real/RESULT.TXT" "build/diff/$label/real/T.EXE"
    {
      echo "[sdl]"
      echo "windowposition=-10000,-10000"   # dosbox-x key; others warn-and-ignore
      echo "window_position = -10000,-10000" # dosbox-staging key
      echo "[cpu]"; echo "core=auto"; echo "cycles=$oracleCycles"
      echo "[dosbox]"; echo "ems=true"
      echo "[autoexec]"
      echo "mount c \"$(winpath "build/diff/$label/real")\""
      if [ -n "$interp" ]; then
        echo "mount d \"$(winpath "$oracle")\""
        echo "c:"
        sed -e 's/\r$//' "$interp"   # runs the interpreter on C:\T.BAS; the program writes RESULT.TXT
      elif [ -n "$template" ]; then
        echo "mount d \"$(winpath "$oracle")\""
        echo "c:"
        sed -e 's/\r$//' "$template"
        echo "T.EXE"
      else
        echo "c:"
        echo "PBC.EXE -CE T.BAS > PBCOUT.TXT"
        echo "T.EXE"
      fi
      echo "echo ok > DONE.TXT"
      echo "exit"
    } > "build/diff/$label/real.conf"
    # The genuine side alone is retried when it leaves no RESULT.TXT: the IDE-only
    # oracles (pb21, tb10, tb11) are driven by autotype, and under a loaded runner a
    # keystroke can land before the menu exists or while it is still compiling - the
    # oracle then never returns to DOS, which no change to OUR compiler can cause or
    # fix. Every failed attempt keeps its DOSBox log. An oracle that still writes
    # nothing is reported as INFRA, an infrastructure error and not an output
    # mismatch: no comparison took place. Our side is never retried, so a flaky
    # result of ours still fails the first time.
    local attempt oracleRan='' attempts=${ORACLE_ATTEMPTS:-3} evidence="$diagnosticsRoot/$label/$name/oracle" why="never started (ORACLE_ATTEMPTS < 1)"
    for ((attempt = 1; attempt <= attempts; ++attempt)); do
      if run_dosbox "build/diff/$label/real.conf" "build/diff/$label/real" && [ -f "build/diff/$label/real/RESULT.TXT" ]; then
        oracleRan=1; break
      fi
      why="DOSBox exited without RESULT.TXT"
      [ -n "$DOSBOX_WATCHDOG" ] && why="watchdog killed DOSBox after $(( ${DOSBOX_TICKS:-600} / 5 )) s"
      [ -f "build/diff/$label/real/T.EXE" ] && why="$why; T.EXE was built"
      mkdir -p "$evidence"
      [ -f "build/diff/$label/real.conf.log" ] && diff_capture_log "build/diff/$label/real.conf.log" "$evidence/DOSBOX.attempt$attempt.LOG"
      [ "$attempt" -lt "$attempts" ] || break
      echo "RETRY $label/$name (real PBC produced no RESULT.TXT, attempt $attempt: $why)"
      rm -f "build/diff/$label/real/RESULT.TXT" "build/diff/$label/real/T.EXE" "build/diff/$label/real/PBCOUT.TXT"
    done
    if [ -z "$oracleRan" ]; then
      echo "INFRA $label/$name (real PBC produced no RESULT.TXT in $attempts attempt(s), last: $why - infrastructure error, not an output mismatch)"
      echo "::error title=Oracle infrastructure error::$label/$name: the genuine compiler produced no RESULT.TXT in $attempts attempt(s) ($why); nothing was compared"
      diff_capture_failure "$evidence" "build/diff/$label/real" "build/diff/$label/real.conf"
      [ -f "build/diff/$label/real/PBCOUT.TXT" ] && tail -5 "build/diff/$label/real/PBCOUT.TXT" | sed 's/^/      /'
      infra=$((infra + 1)); continue
    fi

    # --- our compiler: compile on host, run inside DOSBox -------------------
    # Once per optimizer mode of the program's sidecar (default: one lane with the
    # dialect's default), each against the same oracle RESULT.TXT. Our side
    # compiles exactly the source the oracle ran, END->SYSTEM adaptation included.
    local od="build/diff/$label/ours" real="build/diff/$label/real/RESULT.TXT"
    cp "build/diff/$label/real/T.BAS" "$od/T.BAS"
    local flags=()
    [ -n "$dialect" ] && flags=(--dialect "$dialect")
    {
      echo "[sdl]"
      echo "windowposition=-10000,-10000"   # dosbox-x key; others warn-and-ignore
      echo "window_position = -10000,-10000" # dosbox-staging key
      echo "[cpu]"; echo "core=auto"; echo "cycles=max"
      echo "[dosbox]"; echo "ems=true"
      echo "[autoexec]"
      echo "mount c \"$(winpath "$od")\""
      echo "c:"
      echo "T.EXE"
      echo "echo ok > DONE.TXT"
      echo "exit"
    } > "build/diff/$label/ours.conf"
    local compare mode lane laneDir modeFlags=() directFailed=0
    compare=$(diff_sidecar_compare "$t")
    for mode in $(diff_sidecar_modes "$t"); do
      lane="$label/$name"; laneDir=direct
      [ "$mode" = default ] || { lane="$lane.$mode"; laneDir="direct-$mode"; }
      mapfile -t modeFlags < <(diff_mode_flags "$mode")
      rm -f "$od/RESULT.TXT" "$od/T.EXE"
      if ! $PBC_OURS ${flags[@]+"${flags[@]}"} ${modeFlags[@]+"${modeFlags[@]}"} "$od/T.BAS" -O "$od/T.EXE" > "$od/pbcout.txt" 2>&1; then
        echo "FAIL  $lane (our compile)"; sed 's/^/      /' "$od/pbcout.txt"; fail=1; directFailed=1; continue
      fi
      if ! run_dosbox "build/diff/$label/ours.conf" "$od" || [ ! -f "$od/RESULT.TXT" ]; then
        echo "FAIL  $lane (our EXE produced no RESULT.TXT)"
        diff_capture_failure "$diagnosticsRoot/$label/$name/$laneDir" "$od" "build/diff/$label/ours.conf"
        fail=1; directFailed=1; continue
      fi

      # --- compare -----------------------------------------------------------
      if [ "$compare" = bytes ]; then
        if cmp -s "$real" "$od/RESULT.TXT"; then
          echo "PASS  $lane (byte-identical to genuine $label)"
        else
          echo "FAIL  $lane (file bytes differ from genuine $label)"
          { cmp -l "$real" "$od/RESULT.TXT" 2>&1 || true; } | head -20 | sed 's/^/      /'
          fail=1
        fi
      elif diff -q <(tr -d '\r' < "$real") <(tr -d '\r' < "$od/RESULT.TXT") >/dev/null; then
        echo "PASS  $lane (identical to genuine $label)"
      else
        echo "FAIL  $lane (output differs from genuine $label)"
        { diff <(tr -d '\r' < "$real") <(tr -d '\r' < "$od/RESULT.TXT") || true; } | head -20 | sed 's/^/      /'
        fail=1
      fi
    done
    [ "$directFailed" = 0 ] || continue

    # O0106: the default dialect mode alone never exercises a SPEED-only pass.
    # Run this portable join fixture in both explicit modes against the same oracle.
    if [ "$t" = "$traceFixture" ]; then
      local traceMode traceFlags
      for traceMode in faithful speed; do
        if [ "$traceMode" = faithful ]; then
          traceFlags=(--no-optimize)
        else
          traceFlags=(--optimize -OZF)
        fi
        local traceDir="build/diff/$label/ours"
        rm -f "$traceDir/RESULT.TXT" "$traceDir/T.EXE"
        if ! $PBC_OURS "${flags[@]}" "${traceFlags[@]}" "$traceDir/T.BAS" -O "$traceDir/T.EXE" > "$traceDir/tracecompile.txt" 2>&1; then
          echo "FAIL  $label/$name ($traceMode compile)"
          sed 's/^/      /' "$traceDir/tracecompile.txt"
          fail=1; continue
        fi
        if ! run_dosbox "$traceDir.conf" "$traceDir" || [ ! -f "$traceDir/RESULT.TXT" ]; then
          echo "FAIL  $label/$name ($traceMode EXE produced no RESULT.TXT)"
          diff_capture_failure "$diagnosticsRoot/$label/$name/$traceMode" "$traceDir" "$traceDir.conf"
          fail=1; continue
        fi
        if cmp -s <(tr -d '\r' < "build/diff/$label/real/RESULT.TXT") <(tr -d '\r' < "$traceDir/RESULT.TXT"); then
          echo "PASS  $label/$name ($traceMode identical to genuine $label)"
        else
          echo "FAIL  $label/$name ($traceMode output differs from genuine $label)"
          diff_capture_failure "$diagnosticsRoot/$label/$name/$traceMode" "$traceDir" "$traceDir.conf"
          fail=1
        fi
      done
    fi

    # --- shutdown isolation: verify the same dialect in BOTH explicit optimizer modes ----------
    # This fixture writes its observation before END/SYSTEM and exercises the file-close path.
    # Unlike the historic text-normalized lane, require exact bytes here.
    if [ "$name" = "SHUTDOWN" ]; then
      local shutdownMode shutdownDir="build/diff/$label/ours"
      for shutdownMode in --optimize --no-optimize; do
        rm -f "$shutdownDir/RESULT.TXT" "$shutdownDir/T.EXE"
        if ! $PBC_OURS ${flags[@]+"${flags[@]}"} "$shutdownMode" "$shutdownDir/T.BAS" -O "$shutdownDir/T.EXE" > "$shutdownDir/pbcout.txt" 2>&1; then
          echo "FAIL  $label/$name ($shutdownMode compile)"
          sed 's/^/      /' "$shutdownDir/pbcout.txt"
          fail=1; continue
        fi
        if ! run_dosbox "build/diff/$label/ours.conf" "$shutdownDir" || [ ! -f "$shutdownDir/RESULT.TXT" ]; then
          echo "FAIL  $label/$name ($shutdownMode produced no RESULT.TXT)"
          diff_capture_failure "$diagnosticsRoot/$label/$name/${shutdownMode#--}" "$shutdownDir" "build/diff/$label/ours.conf"
          fail=1; continue
        fi
        if cmp -s "build/diff/$label/real/RESULT.TXT" "$shutdownDir/RESULT.TXT"; then
          echo "PASS  $label/$name ($shutdownMode byte-identical to genuine $label)"
        else
          echo "FAIL  $label/$name ($shutdownMode output differs byte-for-byte from genuine $label)"
          fail=1
        fi
      done
    fi

    # --- round-trip lane: dialect program -> pb35 source -> OPTIMIZED pb35 EXE -------------
    # Proves the back-emitter turns the program back into PB 3.5 source that, recompiled under the
    # pb35 dialect WITH the optimizer on, still produces the genuine oracle's output - i.e. "fully
    # optimized and fully turned back into pb35, yielding the same output". Reuses the real
    # RESULT.TXT already computed above. Runs for EVERY battery: the back-emitter emits a $COMPAT
    # directive that makes the pb35 recompile replicate the source dialect's runtime quirks (PRINT
    # float formatting, 16-bit integer arithmetic, float-to-integer rounding, VAL radix wrapping,
    # ^Z-on-close, constant-folding), so cross-family programs reproduce the oracle byte-for-byte.
    # Known residual: a few QB transcendental edges (LOG(e#)) differ in the 16th significant digit -
    # a sub-ULP x87 difference between the pb35 and QB codegen paths. Disable entirely with RT=0.
    if [ "${RT:-1}" = "1" ]; then
      local od="build/diff/$label/ours"
      rm -f "$od/RESULT.TXT" "$od/T.EXE" "$od/RT.BAS"
      if ! $PBC_OURS ${flags[@]+"${flags[@]}"} --emit-basic "$od/T.BAS" -O "$od/RT.BAS" > "$od/rtemit.txt" 2>&1; then
        echo "FAIL  $label/$name (round-trip emit-basic)"; sed 's/^/      /' "$od/rtemit.txt"; fail=1; continue
      fi
      if ! $PBC_OURS --dialect pb35 --optimize "$od/RT.BAS" -O "$od/T.EXE" > "$od/rtcomp.txt" 2>&1; then
        echo "FAIL  $label/$name (round-trip pb35 recompile)"; sed 's/^/      /' "$od/rtcomp.txt"; fail=1; continue
      fi
      if ! run_dosbox "build/diff/$label/ours.conf" "$od" || [ ! -f "$od/RESULT.TXT" ]; then
        echo "FAIL  $label/$name (round-trip EXE produced no RESULT.TXT)"
        diff_capture_failure "$diagnosticsRoot/$label/$name/roundtrip" "$od" "build/diff/$label/ours.conf"
        fail=1; continue
      fi
      if diff -q <(tr -d '\r' < "build/diff/$label/real/RESULT.TXT") <(tr -d '\r' < "$od/RESULT.TXT") >/dev/null; then
        echo "PASS  $label/$name (round-trip pb35 identical to genuine $label)"
      else
        echo "FAIL  $label/$name (round-trip pb35 output differs from genuine $label)"
        { diff <(tr -d '\r' < "build/diff/$label/real/RESULT.TXT") <(tr -d '\r' < "$od/RESULT.TXT") || true; } | head -20 | sed 's/^/      /'
        fail=1
      fi
    fi
  done
}

shopt -s nullglob

# --- main battery: PB 3.5 (the default dialect) ------------------------------
PB35="${PB35_DIR:-tools/pb35}"
if [ -f "$PB35/PBC.EXE" ]; then
  tests=( tests/diff/*.BAS tests/diff/*.bas )
  [ ${#tests[@]} -gt 0 ] || { echo "::error::no tests/diff/*.BAS"; exit 1; }
  rm -rf build/diff && mkdir -p build/diff
  run_battery "$PB35" "" "${tests[@]}"
else
  echo "::notice::real PBC.EXE not found in $PB35 - differential tests skipped."
  exit 0
fi

# --- pb36 optimizer pass: same batteries except documented language changes ---
pb36_tests=()
for t in "${tests[@]}"; do
  if diff_sidecar_excludes_pb36 "$t"; then
    echo "SKIP  pb36/$(basename "${t%.*}") (intentional dialect difference)"
  else
    pb36_tests+=( "$t" )
  fi
done
if [ ${#pb36_tests[@]} -gt 0 ]; then
  run_battery "$PB35" "pb36" "${pb36_tests[@]}"
fi

# --- showcase lane: what the back-emitter makes of tests/showcase/, built by genuine PBC -------
# The round-trip lane above rebuilds a lift with our own pb35, which takes more than PBC 3.50 does.
# Here the genuine compiler builds the lift of every showcase program, and the program has to print its
# .expected file. PRINT reaches only the screen, so it goes to a file; PBC pads numbers with a blank that
# the .expected files do not keep, so trailing blanks do not count.
run_showcase_lifts() { # $1 = genuine compiler directory
  local t name dir=build/diff/showcase attempt
  for t in tests/showcase/*.BAS; do
    name=$(basename "${t%.*}")
    rm -rf "$dir"; mkdir -p "$dir"; cp -r "$1/." "$dir/"
    if ! $PBC_OURS --dialect pb36 --emit-basic "$t" -O "$dir/LIFT.TXT" > "$dir/emit.txt" 2>&1; then
      echo "FAIL  showcase/$name (emit-basic)"; sed 's/^/      /' "$dir/emit.txt"; fail=1; continue
    fi
    { echo 'OPEN "RESULT.TXT" FOR OUTPUT AS #9'; sed -E 's/\bPRINT\b/PRINT #9,/g' "$dir/LIFT.TXT"; } | sed 's/\r*$/\r/' > "$dir/T.BAS"
    {
      echo "[sdl]"; echo "windowposition=-10000,-10000"; echo "window_position = -10000,-10000"
      echo "[cpu]"; echo "core=auto"; echo "cycles=max"
      echo "[autoexec]"
      echo "mount c \"$(winpath "$dir")\""
      echo "c:"
      echo "PBC.EXE -CE T.BAS > PBCOUT.TXT"
      echo "T.EXE"
      echo "echo ok > DONE.TXT"
      echo "exit"
    } > "$dir.conf"
    for ((attempt = 1; attempt <= ${ORACLE_ATTEMPTS:-3}; ++attempt)); do
      run_dosbox "$dir.conf" "$dir" && [ -f "$dir/DONE.TXT" ] && break
    done
    if [ ! -f "$dir/DONE.TXT" ]; then
      echo "INFRA showcase/$name (DOSBox did not finish)"; infra=$((infra + 1))
    elif [ ! -f "$dir/T.EXE" ]; then
      echo "FAIL  showcase/$name (genuine PBC rejects the lift)"; tail -5 "$dir/PBCOUT.TXT" | sed 's/^/      /'; fail=1
    elif diff <(tr -d '\r' < "$dir/RESULT.TXT" | sed 's/ *$//') <(tr -d '\r' < "tests/showcase/$name.expected" | sed 's/ *$//') > "$dir/diff.txt"; then
      echo "PASS  showcase/$name (lift built by genuine PBC prints the expected output)"
    else
      echo "FAIL  showcase/$name (lift built by genuine PBC prints something else)"; head -20 "$dir/diff.txt" | sed 's/^/      /'; fail=1
    fi
  done
  rm -rf "$dir"
}
case "${DIFF_SHARD:-1/1}" in 1/*) run_showcase_lifts "$PB35" ;; esac   # eight programs: one shard takes them

# --- dialect batteries: tests/diff/<dialect>/ + tools/<dialect>/ oracle ------
# PB dialects ship PBC.EXE; every other family (QB/PDS/TB/...) ships an
# oracle.conf command template next to its battery (see run_battery above).
# Root programs join further batteries through their sidecar's `batteries:` key;
# a named dialect without a tests/diff/<dialect>/ directory runs those alone.
dirs=( tests/diff/*/ )
for dialect in $(diff_sidecar_extra_dialects "${tests[@]}"); do dirs+=( "tests/diff/$dialect/" ); done
for dir in "${dirs[@]}"; do
  dialect=$(basename "$dir")
  [ "$dialect" = "pb36" ] && continue # pb36 runs against the pb35 oracle above
  var="$(echo "$dialect" | tr '[:lower:]' '[:upper:]')_DIR"
  oracle="${!var:-tools/$dialect}"
  dtests=( "$dir"*.BAS "$dir"*.bas )
  for t in "${tests[@]}"; do diff_sidecar_in_battery "$t" "$dialect" && dtests+=( "$t" ); done
  [ ${#dtests[@]} -gt 0 ] || continue
  if [ -f "$oracle/PBC.EXE" ] \
     || { [ -f "$dir/oracle.conf" ] && [ -d "$oracle" ]; } \
     || { [ -f "$dir/oracle.interpreter" ] && [ -d "$oracle" ] && [ -n "$(ls -A "$oracle" 2>/dev/null)" ]; }; then
    blocker=$(battery_blocker "${dir%/}" "$oracle")
    if [ -n "$blocker" ]; then
      echo "SKIP  $dialect battery (${#dtests[@]} file(s)) - oracle cannot run here: $blocker"
    else
      run_battery "$oracle" "$dialect" "${dtests[@]}"
    fi
  else
    echo "SKIP  $dialect battery (${#dtests[@]} file(s)) - no oracle in $oracle (stage the toolchain there to activate)"
  fi
done

# Exit 1: our output differed from the oracle's (or ours produced none). Exit 2: only
# infrastructure errors - a genuine oracle never wrote RESULT.TXT, so those programs
# were not compared at all. Both fail the job; neither is reported as the other.
if [ "$infra" -gt 0 ]; then
  echo "INFRA $infra program(s) not compared: the genuine oracle produced no RESULT.TXT (evidence under $diagnosticsRoot)"
fi
[ "$fail" -eq 0 ] || exit 1
[ "$infra" -eq 0 ] || exit 2
exit 0
