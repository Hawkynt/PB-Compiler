# 6502 seekable files beyond the RAM cache (#606)

## Requirements

- **Must:** Given a BINARY or RANDOM file larger than 4096 bytes, when it is opened,
  read, modified, sought or closed, the logical byte positions, lengths and contents
  must agree with the portable file ABI. Opening a pre-existing sequential file
  must not change its bytes. Writes spanning the cache boundary must preserve
  adjacent bytes; gaps created by seeking past EOF must read as zeros.
- **Must:** Given a modified file, when explicitly closed or the program returns
  to BASIC, the exact logical bytes must persist and be readable on reopening.
- **Must:** Keep the existing sequential on-disk representation and small-file
  behavior. Use a 1541 REL scratch file for overflow rather than growing RAM
  in proportion to file length. Never overwrite an unrelated scratch-name collision.
- **Should:** Preserve the existing one-seekable-file restriction and bounded
  memory footprint. Report drive/capacity errors rather than wrapping offsets or
  silently treating a failed transfer as successful.
- **Could:** Increase the signed 16-bit position range in a separate change.
- **Won't:** Change the portable ABI or introduce a new dependency.

## Drive protocol

Commodore 1541 User's Guide, chapter 7
([creation](https://www.manualslib.com/manual/841909/Commodore-1541.html?page=42),
[positioning](https://www.manualslib.com/manual/1252899/Commodore-1541.html?page=44),
[expansion](https://www.manualslib.com/manual/1088969/Commodore-1541.html?page=35),
[record writing](https://www.manualslib.com/manual/1088969/Commodore-1541.html?page=36)):
create a REL file with name, L and a binary record length; send P, secondary
address + 96, record low, record high and one-based byte position to channel 15.
Positioning beyond the last record reports 50; writing creates the record.
Writes may pad the remainder of a record, so update whole records. Use a
nonzero end marker to distinguish trailing binary zeros from DOS padding.
The scratch file is separate from the user's raw sequential bytes and is
removed on normal close. The runtime keeps the exact logical length separately.
The manual supplies protocol facts only; no external implementation is copied.

## Acceptance examples

- Given a new BINARY file, seek to 4094 and write four bytes, close, reopen and
  read across that boundary: the four bytes and the exact file length survive.
- Given a seeded file larger than 4096 bytes, overwrite an interior range,
  then read from both sides of that range, close and inspect the persisted bytes.
- Given RANDOM records straddling or beyond 4096 bytes, PUT out of order and
  GET them after reopening; the byte gap is zero-filled and LOF is exact.
- Given a position outside the supported range or a drive that cannot allocate
  the overflow storage, fail without writing outside the cache or replacing
  an unrelated file.
