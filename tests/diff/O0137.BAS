' O0137: short word-lane XOR loop, with input values supplied through DATA.
$CPU 80386
$OPTIMIZE SPEED
DIM a%(1 TO 5), b%(1 TO 5), c%(1 TO 5), i%
FOR i% = 1 TO 5
  READ a%(i%), b%(i%)
NEXT i%
FOR i% = 1 TO 5
  c%(i%) = a%(i%) XOR b%(i%)
NEXT i%
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 1 TO 5
  PRINT #1, c%(i%)
NEXT i%
CLOSE #1
END
DATA -1,0,1,2,32767,-1,-32768,32767,7,8
