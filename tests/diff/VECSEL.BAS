' O0256: signed per-lane selection, equality, zero arms, tail and final counter.
$OPTIMIZE SPEED
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DIM a%(0 TO 12), b%(0 TO 12), c%(0 TO 12), i%
FOR i% = 0 TO 12
  a%(i%) = i% * 37 - 185
  b%(i%) = i% * 73 - 365
NEXT i%
FOR i% = 1 TO 11
  IF a%(i%) > b%(i%) THEN c%(i%) = b%(i%) ELSE c%(i%) = a%(i%)
NEXT i%
PRINT #1, i%
FOR i% = 0 TO 12
  PRINT #1, c%(i%)
NEXT i%
FOR i% = 1 TO 11
  IF a%(i%) >= 0 THEN c%(i%) = a%(i%) ELSE c%(i%) = 0
NEXT i%
PRINT #1, i%
FOR i% = 0 TO 12
  PRINT #1, c%(i%)
NEXT i%
CLOSE #1
END
