' O0164: identical residual bindings, conflicting bindings, and general calls.
DECLARE FUNCTION Scale%(BYVAL mode%, BYVAL v%)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR n% = 1 TO 5
  a% = Scale%(1, n%)
  b% = Scale%(2, n%)
  c% = Scale%(n%, n%)
  d% = Scale%(1, n% + 1)
  PRINT #1, a%; b%; c%; d%
NEXT n%
CLOSE #1
END

FUNCTION Scale%(BYVAL mode%, BYVAL v%)
  SELECT CASE mode%
    CASE 1
      Scale% = v% * (mode% + 2)
    CASE 2
      Scale% = v% - (mode% + 3)
    CASE ELSE
      Scale% = v% + mode%
  END SELECT
END FUNCTION
