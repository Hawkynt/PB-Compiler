' O0084: repeated reads in a straight-line run; a later assignment must
' invalidate the cached value. Compare RESULT.TXT with the vintage oracle.
$OPTIMIZE SPEED
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DATA 5, -7
FOR k% = 1 TO 2
  READ w%
  a% = w% + 1
  b% = w% * 2
  c% = w% - 3
  PRINT #1, a%; b%; c%
  w% = w% + 10
  a% = w% + 1
  b% = w% * 2
  c% = w% - 3
  PRINT #1, a%; b%; c%
NEXT k%
CLOSE #1
END
