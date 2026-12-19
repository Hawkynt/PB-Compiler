# Copy an emulator log as evidence, whole up to DIFF_LOG_LIMIT bytes (default 1 MiB). A longer
# one keeps its first quarter and its last three quarters of that budget around a line naming
# the cut: a guest stuck in an illegal-opcode loop makes DOSBox-X log gigabytes, and CI uploads
# this directory.
diff_capture_log() { # $1 = log file, $2 = destination
  local limit=${DIFF_LOG_LIMIT:-1048576} size
  size=$(wc -c < "$1")
  if [ "$size" -le "$limit" ]; then
    cp "$1" "$2"
    return 0
  fi
  {
    head -c $((limit / 4)) "$1"
    printf '\n... [%d bytes of this log cut] ...\n' $((size - limit))
    tail -c $((limit - limit / 4)) "$1"
  } > "$2"
}

# Preserve text evidence before the next differential case reuses its directory.
# Never copy oracle executables, objects, libraries, or arbitrary guest files.
diff_capture_failure() { # $1 = capture directory, $2 = guest directory, $3 = config file
  local capture="$1" guest="$2" conf="$3" file
  mkdir -p "$capture"
  for file in T.BAS RT.BAS RESULT.TXT DONE.TXT PBCOUT.TXT BCLOG.TXT LINKLOG.TXT \
      pbcout.txt rtemit.txt rtcomp.txt; do
    if [ -f "$guest/$file" ] && [ ! -L "$guest/$file" ]; then
      cp "$guest/$file" "$capture/$file"
    fi
  done
  if [ -f "$conf" ]; then
    cp "$conf" "$capture/DOSBOX.CONF"
  fi
  if [ -f "${conf}.log" ]; then
    diff_capture_log "${conf}.log" "$capture/DOSBOX.LOG"
  fi
  # Names and sizes distinguish an IDE stall from a generated program stall
  # without publishing proprietary toolchain bytes.
  (cd "$guest" && LC_ALL=C find . -maxdepth 1 -type f -printf '%f\t%s bytes\n' | LC_ALL=C sort) \
    > "$capture/FILES.TXT"
  echo "      failure evidence: $capture"
  sed 's/^/      /' "$capture/FILES.TXT"
  if [ -f "$capture/DOSBOX.LOG" ]; then
    tail -n 30 "$capture/DOSBOX.LOG" | sed 's/^/      /'
  fi
}
