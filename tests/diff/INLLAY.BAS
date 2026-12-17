' O0401: repeated nontrivial calls must preserve BYREF updates, branch results
' and evaluation order whether the layout budget keeps a call or clones it.
DECLARE FUNCTION Stepper%(BYVAL x%, s%)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
s% = 0
FOR i% = 1 TO 5
  a% = Stepper%(i%, s%)
  b% = Stepper%(i% + 1, s%)
  c% = Stepper%(i% + 2, s%)
  PRINT #1, a%; b%; c%; s%
NEXT i%
a% = Stepper%(7, s%)
b% = Stepper%(8, s%)
c% = Stepper%(9, s%)
d% = Stepper%(10, s%)
PRINT #1, a%; b%; c%; d%; s%
CLOSE #1
END
FUNCTION Stepper%(BYVAL x%, s%)
  s% = s% + 1
  v% = x% + s%
  IF x% MOD 2 = 0 THEN
    v% = v% * 2
  ELSE
    v% = v% + 3
  END IF
  Stepper% = v%
END FUNCTION
