' O0110: runtime initial values, invariant coefficients, negative and zero-trip loops.
' The derived expression and the original FOR counter must both survive optimization.
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR k% = 1 TO 3
  b% = k% * 7
  s% = k% + 2
  t% = k% + 4
  FOR i% = s% TO t%
    j% = b% + i% * k%
    PRINT #1, j%
  NEXT i%
  PRINT #1, i%
  FOR i% = t% TO s% STEP -1
    j% = b% - i% * k%
    PRINT #1, j%
  NEXT i%
  PRINT #1, i%
  FOR i% = t% TO s%
    PRINT #1, b% + i% * k%
  NEXT i%
  PRINT #1, i%
NEXT k%
CLOSE #1
END
