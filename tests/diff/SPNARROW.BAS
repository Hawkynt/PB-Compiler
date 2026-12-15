$OPTIMIZE SPEED
DIM a&(0 TO 7), i%, s&, p&
a&(0) = -32769
a&(1) = -32768
a&(2) = -1
a&(3) = 0
a&(4) = 1
a&(5) = 32767
a&(6) = 32768
a&(7) = 65536
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 0 TO 7
  p& = a&(i%) * 101
  s& = s& + p&
  PRINT #1, p&; s&
NEXT i%
CLOSE #1
