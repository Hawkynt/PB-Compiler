#!/usr/bin/env python3
"""gen-optimization-status.py - regenerate the optimization status views from the pages.

Every page under docs/optimizations/ carries its own **Status** row, and that page is the source of
truth. Two catalogues show it - the root README and the docs/optimizations/README.md index - each as
the status icon in front of every catalogue row and as the "Where it stands" tally. Both views are
derived, so this script writes them and nothing else; the names and descriptions stay hand-written.

Pull requests do not edit those views. Every optimization pull request used to bump the same
tally lines and its own rows' icons, so any two of them conflicted and the merge train could land
only one per run. A pull request changes its page; after the train lands it, `generate.yml` runs
this on main and proposes the refreshed catalogues as a `generated` pull request.

    gen-optimization-status.py           # rewrite both catalogues in place
    gen-optimization-status.py --check   # exit 1 (and say what differs) when either is stale
"""
import pathlib
import re
import sys

_ROOT = pathlib.Path(__file__).resolve().parent.parent
_PAGES = _ROOT / "docs" / "optimizations"
_CATALOGUES = (_ROOT / "README.md", _PAGES / "README.md")

_MARKERS = ("✅", "\U0001F7E1", "⬜")                     # implemented, partial, planned
_PAGE_ID = re.compile(r"^([A-Z]\d{4})-")
_PAGE_STATUS = re.compile(r"^\|\s*\*\*Status\*\*\s*\|\s*(\S+)", re.MULTILINE)
# A catalogue row links its page: from the root as docs/optimizations/O0001-..., from the index as O0001-...
_ROW = re.compile(r"^(\|\s*)(\S+)(\s*\|\s*\[([A-Z]\d{4})\]\((?:docs/optimizations/)?\4-)", re.MULTILINE)
_FAMILY = re.compile(r"^\| ([A-Z]) — [^|]*\|[^\n]*$", re.MULTILINE)
_ALL = re.compile(r"^\| \*\*all\*\* \|[^\n]*$", re.MULTILINE)


def page_statuses():
  statuses = {}
  for path in sorted(_PAGES.glob("*.md")):
    match = _PAGE_ID.match(path.name)
    if not match:
      continue                                            # the index page itself
    status = _PAGE_STATUS.search(path.read_text(encoding="utf-8"))
    if not status:
      sys.exit(f"{path.relative_to(_ROOT)}: no **Status** row")
    if status.group(1) not in _MARKERS:
      sys.exit(f"{path.relative_to(_ROOT)}: status {status.group(1)} is not one of {' '.join(_MARKERS)}")
    statuses[match.group(1)] = status.group(1)
  return statuses


def tally_cells(counts):
  return [counts.get(marker, 0) for marker in _MARKERS] + [sum(counts.values())]


def regenerate(readme, statuses):
  unknown = sorted({m.group(4) for m in _ROW.finditer(readme)} - statuses.keys())
  if unknown:
    sys.exit(f"README rows without a page: {', '.join(unknown)}")
  readme = _ROW.sub(lambda m: m.group(1) + statuses[m.group(4)] + m.group(3), readme)

  families = {}
  for status_id, status in statuses.items():
    counts = families.setdefault(status_id[0], {})
    counts[status] = counts.get(status, 0) + 1

  seen = set()

  def family_row(match):
    letter = match.group(1)
    seen.add(letter)
    label = match.group(0).split("|")[1]
    return "|" + label + "|" + "".join(f" {cell} |" for cell in tally_cells(families.get(letter, {})))

  readme = _FAMILY.sub(family_row, readme)
  missing = sorted(families.keys() - seen)
  if missing:
    sys.exit(f"README tally has no family row for: {', '.join(missing)}")

  total = {}
  for counts in families.values():
    for status, count in counts.items():
      total[status] = total.get(status, 0) + count
  all_row = "| **all** |" + "".join(f" **{cell}** |" for cell in tally_cells(total))
  readme, replaced = _ALL.subn(lambda _: all_row, readme)
  if replaced != 1:
    sys.exit(f"README needs exactly one **all** tally row, found {replaced}")
  return readme


def main(argv):
  check = argv[1:] == ["--check"]
  if argv[1:] and not check:
    sys.exit(__doc__)
  statuses = page_statuses()
  stale_any = False
  for catalogue in _CATALOGUES:
    current = catalogue.read_text(encoding="utf-8")
    wanted = regenerate(current, statuses)
    if wanted == current:
      continue
    if check:
      stale = [line for line in wanted.splitlines() if line not in set(current.splitlines())]
      name = catalogue.relative_to(_ROOT).as_posix()
      print(f"{name} optimization status is stale; run scripts/gen-optimization-status.py", file=sys.stderr)
      print("\n".join(stale[:20]), file=sys.stderr)
      stale_any = True
    else:
      catalogue.write_text(wanted, encoding="utf-8")
  return 1 if stale_any else 0


if __name__ == "__main__":
  sys.exit(main(sys.argv))
