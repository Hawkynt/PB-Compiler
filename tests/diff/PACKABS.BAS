' O0258: in-place absolute value, odd trip count, untouched guard elements and final counter.
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DIM A%(17)
FOR I% = 0 TO 17
  A%(I%) = I% - 8
NEXT I%
FOR I% = 1 TO 15
  IF A%(I%) < 0 THEN A%(I%) = -A%(I%)
NEXT I%
PRINT #1, I%
FOR I% = 0 TO 17
  PRINT #1, A%(I%)
NEXT I%
CLOSE #1
END
