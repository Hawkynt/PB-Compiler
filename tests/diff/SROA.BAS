' O0059: copied fields overwritten on all paths, overwritten on one path only,
' and read on a later loop iteration must retain exactly their original values.
DECLARE FUNCTION Probe%(BYVAL x%, BYVAL y%)
TYPE Pair
  A AS INTEGER
  B AS INTEGER
END TYPE
OPEN "RESULT.TXT" FOR OUTPUT AS #1
PRINT #1, Probe%(0, 4)
PRINT #1, Probe%(3, 4)
CLOSE #1
END

FUNCTION Probe%(BYVAL x%, BYVAL y%)
  DIM src AS Pair
  DIM dst AS Pair
  DIM i AS INTEGER
  DIM total AS INTEGER
  src.A = x%
  src.B = y%
  dst = src
  IF x% = 0 THEN
    dst.B = 7
  ELSE
    dst.B = 8
  END IF
  total = dst.A + dst.B
  dst = src
  IF x% = 0 THEN dst.B = 9
  total = total + dst.B
  FOR i = 1 TO 3
    total = total + dst.A
    dst = src
  NEXT i
  Probe% = total
END FUNCTION
