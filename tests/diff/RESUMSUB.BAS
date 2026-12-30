' RESUME and RESUME NEXT go back into the procedure that raised the error (#965).
OPEN "RESULT.TXT" FOR OUTPUT AS #1
ON ERROR GOTO Trap

' RESUME NEXT goes on inside the SUB, with its parameters and locals intact
Show 0
Show 1

' ... two calls deep, and the caller in between goes on as well
Outer 3

' ... in a loop, each round raising again
Rounds 3

' RESUME tries the failed statement of the SUB again
denominator% = 0
Retry 12
PRINT #1, "end"
CLOSE #1
END

Trap:
PRINT #1, "trap"; ERR
IF ERR = 11 THEN
  denominator% = 4
  RESUME
END IF
RESUME NEXT

SUB Show(BYVAL x%)
  IF x% = 0 THEN ERROR 5
  PRINT #1, "show"; x%
END SUB

SUB Outer(BYVAL n%)
  LOCAL kept%
  kept% = n% * 10
  Inner n%
  PRINT #1, "outer"; n%; kept%
END SUB

SUB Inner(BYVAL n%)
  LOCAL text$
  text$ = STRING$(n%, "x")
  ERROR 6
  PRINT #1, "inner "; text$
END SUB

SUB Rounds(BYVAL n%)
  LOCAL i%
  FOR i% = 1 TO n%
    ERROR 7
    PRINT #1, "round"; i%
  NEXT i%
END SUB

SUB Retry(BYVAL n%)
  SHARED denominator%
  LOCAL q%
  q% = n% \ denominator%
  PRINT #1, "quotient"; q%
END SUB
