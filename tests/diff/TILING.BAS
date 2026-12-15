' O0124: transpose a rectangle larger than the 486 L1, with partial edge tiles.
' Keep this fixture in the PB 3.5 grammar for the genuine compiler oracle.
DIM a%(0 TO 64, 0 TO 66)
DIM b%(0 TO 66, 0 TO 64)
DIM i%, j%, bad%
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 0 TO 64
  FOR j% = 0 TO 66
    a%(i%, j%) = i% * 100 + j%
  NEXT j%
NEXT i%
FOR i% = 0 TO 64
  FOR j% = 0 TO 66
    b%(j%, i%) = a%(i%, j%)
  NEXT j%
NEXT i%
PRINT #1, i%; j%
bad% = 0
FOR i% = 0 TO 64
  FOR j% = 0 TO 66
    IF b%(j%, i%) <> i% * 100 + j% THEN bad% = bad% + 1
  NEXT j%
NEXT i%
PRINT #1, bad%; b%(0, 0); b%(66, 64); b%(31, 32)
CLOSE #1
END
