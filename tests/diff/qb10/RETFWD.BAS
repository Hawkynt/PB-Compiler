' O0102: result forwarding in dialects with DEF FN instead of FUNCTION.
DEF FNP$(n%, s$)
  FNP$ = ""
  IF n% = 0 THEN EXIT DEF
  FNP$ = "old"
  IF n% = 1 THEN
    FNP$ = s$ + "!"
  ELSE
    FNP$ = s$ + "?"
  END IF
END DEF
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR mode% = 0 TO 2
  seed$ = CHR$(65 + mode%)
  PRINT #1, "["; FNP$(mode%, seed$); "]"; seed$
NEXT mode%
CLOSE #1
SYSTEM
