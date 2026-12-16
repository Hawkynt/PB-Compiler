' O0058: two LONG accumulators and a LONG counter over a near array.
' The second loop keeps both values live over a file-output call.
$CPU 80386
$OPTIMIZE SPEED
DIM a&(0 TO 127)
FOR i% = 0 TO 127
  a&(i%) = i% * 100003& - 700001&
NEXT i%
OPEN "RESULT.TXT" FOR OUTPUT AS #1
sum& = 0
mask& = 0
FOR i& = 0 TO 127
  sum& = sum& + a&(i&)
  mask& = mask& XOR a&(i&)
NEXT i&
PRINT #1, sum&; mask&; i&
sum& = 0
mask& = 0
FOR i% = 0 TO 127
  sum& = sum& + a&(i%)
  mask& = mask& XOR a&(i%)
  IF i% MOD 17 = 0 THEN PRINT #1, sum&; mask&
NEXT i%
PRINT #1, sum&; mask&; i%
CLOSE #1
END
