' O0228: arithmetic-series folding must preserve the initial total and final counter.
$OPTIMIZE SPEED
OPEN "RESULT.TXT" FOR OUTPUT AS #9
s% = 7
FOR i% = 1 TO 100
  s% = s% + i%
NEXT i%
PRINT #9, s%; i%
s% = -5
FOR i% = 100 TO 1 STEP -3
  s% = i% + s%
NEXT i%
PRINT #9, s%; i%
s% = 17
FOR i% = 5 TO 1
  s% = s% + i%
NEXT i%
PRINT #9, s%; i%
CLOSE #9
END
