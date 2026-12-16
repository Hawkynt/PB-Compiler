# Per-program options for scripts/run-diff-tests.sh.
#
# A differential program <NAME>.BAS may have an optional sidecar <NAME>.diff
# next to it: plain `key: value` lines, each key at most once. Blank lines and
# full-line `#` comments are ignored; CRLF is tolerated.
#
#   modes: off on        our side is compiled once per mode and each EXE is
#                        compared against the same oracle RESULT.TXT.
#                          default  no optimizer switch (the dialect's default)
#                          off      --no-optimize
#                          on       --optimize
#                          speed    --optimize -OZF
#                        Without the key: `default`, the single classic lane.
#                        PASS/FAIL lines name the lane <NAME>.<mode>; the
#                        `default` lane keeps the plain <NAME>.
#   compare: bytes       direct lanes compare RESULT.TXT byte for byte (CRLF and
#                        ^Z included) instead of the default `text` comparison,
#                        which ignores CRs. The round-trip lane always uses text.
#   batteries: all !gw   ROOT programs only: also run in these dialect batteries
#                        (pb35 always runs root programs; pb36 does unless explicitly excluded
#                        by !pb36 for a documented language-semantic difference). `all` = every
#                        tests/diff/<dialect>/ battery, `!<dialect>` removes one,
#                        a named dialect without a directory still runs when its
#                        oracle is staged in tools/<dialect>/.
#
# Interpreter batteries need no sidecar entry for END: a program whose last
# non-blank line is `<n> END` runs as `<n> SYSTEM` there, on both sides.

diff_sidecar_of() { # $1 = program -> sidecar path (may not exist)
  echo "${1%.*}.diff"
}

# Value of key $2 in the sidecar of program $1; nothing when absent.
diff_sidecar_value() { # $1 = program, $2 = key
  local sidecar
  sidecar=$(diff_sidecar_of "$1")
  [ -f "$sidecar" ] || return 0
  # Plain [ \t] classes: CI's awk may be mawk.
  tr -d '\r' < "$sidecar" | awk -v key="$2" '
    /^[ \t]*(#|$)/ { next }
    {
      k = $0; sub(/[ \t]*:.*/, "", k); sub(/^[ \t]+/, "", k)
      if (k != key) next
      v = $0; sub(/^[^:]*:[ \t]*/, "", v); sub(/[ \t]+$/, "", v)
      gsub(/[ \t]+/, " ", v)
      print v
    }'
}

# The optimizer modes of program $1, one per line.
diff_sidecar_modes() { # $1 = program
  local modes
  modes=$(diff_sidecar_value "$1" modes)
  [ -n "$modes" ] || modes=default
  printf '%s\n' $modes
}

# Our compiler switches for mode $1, one per line.
diff_mode_flags() { # $1 = mode
  case "$1" in
    off) echo --no-optimize ;;
    on) echo --optimize ;;
    speed) printf '%s\n' --optimize -OZF ;;
  esac
}

diff_sidecar_compare() { # $1 = program -> text | bytes
  local compare
  compare=$(diff_sidecar_value "$1" compare)
  echo "${compare:-text}"
}

# Is root program $1 explicitly excluded from the pb36 compatibility lane?
diff_sidecar_excludes_pb36() {
  local tok
  for tok in $(diff_sidecar_value "$1" batteries); do
    [ "$tok" != '!pb36' ] || return 0
  done
  return 1
}

# Does root program $1 also join the battery of dialect $2?
diff_sidecar_in_battery() { # $1 = program, $2 = dialect
  local tok included=1
  for tok in $(diff_sidecar_value "$1" batteries); do
    case "$tok" in
      all) [ -d "tests/diff/$2" ] && included=0 ;;
      "$2") included=0 ;;
    esac
  done
  for tok in $(diff_sidecar_value "$1" batteries); do
    [ "$tok" = "!$2" ] && included=1
  done
  return $included
}

# Dialects that root sidecars name explicitly but that have no tests/diff/<dialect>/.
diff_sidecar_extra_dialects() { # $@ = root programs
  local t tok
  for t in "$@"; do
    for tok in $(diff_sidecar_value "$t" batteries); do
      case "$tok" in all|!*|pb35|pb36) continue ;; esac
      [ -d "tests/diff/$tok" ] || echo "$tok"
    done
  done | LC_ALL=C sort -u
}

# Copy source $1 to $2; when the last non-blank line is `<n> END` (CRLF
# tolerated) it becomes `<n> SYSTEM`, so an interpreter returns to DOS.
diff_interpreter_source() { # $1 = source, $2 = destination
  local line
  line=$(awk '
    BEGIN { eof = sprintf("%c", 26) }
    { s = $0; sub(/\r$/, "", s); t = s; gsub(eof, "", t) }
    t ~ /[^ \t]/ { last = NR; isEnd = (s ~ /^[ \t]*[0-9]+[ \t]+END[ \t]*$/) }
    END { if (last && isEnd) print last }' "$1")
  if [ -n "$line" ]; then
    sed "${line}s/END/SYSTEM/" "$1" > "$2"
  else
    cp "$1" "$2"
  fi
}

# Every problem in the sidecars under tests/diff, one per line; nothing when valid.
diff_sidecar_problems() { # $1 = tests/diff root
  local sidecar base line key value tok seen root
  for sidecar in "$1"/*.diff "$1"/*/*.diff; do
    [ -f "$sidecar" ] || continue
    base="${sidecar%.diff}"
    [ -f "$base.BAS" ] || [ -f "$base.bas" ] || echo "$sidecar: no program $(basename "$base").BAS next to it"
    root=0; [ "$(dirname "$sidecar")" = "$1" ] && root=1
    seen=" "
    while IFS= read -r line || [ -n "$line" ]; do
      line="${line%$'\r'}"
      line="${line#"${line%%[![:space:]]*}"}"
      case "$line" in ''|'#'*) continue ;; esac
      case "$line" in *:*) ;; *) echo "$sidecar: not a 'key: value' line: $line"; continue ;; esac
      key="${line%%:*}"; key="${key//[[:space:]]/}"
      value="${line#*:}"
      case "$seen" in *" $key "*) echo "$sidecar: duplicate key '$key'" ;; esac
      seen="$seen$key "
      case "$key" in
        modes)
          [ -n "${value//[[:space:]]/}" ] || echo "$sidecar: modes is empty"
          for tok in $value; do
            case "$tok" in default|off|on|speed) ;; *) echo "$sidecar: unknown mode '$tok' (default|off|on|speed)" ;; esac
          done ;;
        compare)
          case "$(echo $value)" in text|bytes) ;; *) echo "$sidecar: unknown compare '$(echo $value)' (text|bytes)" ;; esac ;;
        batteries)
          [ "$root" = 1 ] || echo "$sidecar: batteries applies to root tests/diff programs only"
          for tok in $value; do
            [[ "$tok" =~ ^!?[a-z0-9]+$ ]] || echo "$sidecar: bad battery '$tok'"
          done ;;
        *) echo "$sidecar: unknown key '$key' (modes|compare|batteries)" ;;
      esac
    done < "$sidecar"
  done
  return 0
}
