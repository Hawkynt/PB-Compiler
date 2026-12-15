' O0102: empty, overwritten and joined owned string results.
DECLARE FUNCTION PickResult$(mode%, seed$)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR mode% = 0 TO 2
  seed$ = CHR$(65 + mode%)
  PRINT #1, "["; PickResult$(mode%, seed$); "]"; seed$
NEXT mode%
CLOSE #1
SYSTEM
FUNCTION PickResult$(mode%, seed$)
  scratch$ = seed$ + "!"
  IF mode% = 0 THEN EXIT FUNCTION
  PickResult$ = "old"
  IF mode% = 1 THEN
    PickResult$ = scratch$
  ELSE
    PickResult$ = seed$ + "?"
  END IF
END FUNCTION
