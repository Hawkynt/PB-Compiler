' O0125: in-place rectangular wavefront, with nonzero lower bounds and live-out FOR counters.
DIM g%(0 TO 7, 0 TO 7), i%, j%
FOR i% = 1 TO 5
  FOR j% = 1 TO 6
    g%(i%, j%) = g%(i% - 1, j%) + g%(i%, j% - 1) + 1
  NEXT j%
NEXT i%
OPEN "RESULT.TXT" FOR OUTPUT AS #1
PRINT #1, i%; j%
FOR i% = 0 TO 7
  FOR j% = 0 TO 7
    PRINT #1, g%(i%, j%);
  NEXT j%
  PRINT #1,
NEXT i%
CLOSE #1
END
