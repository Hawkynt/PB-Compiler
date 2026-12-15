' O0091: portable byte-widening oracle; Pentium/P6 selection is covered by backend tests.
' Exercise both zero and the sign bit of a byte without narrowing the result.
$CPU 80386
$OPTIMIZE SPEED
DIM v AS BYTE, w AS WORD, d AS LONG
DIM i%
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 0 TO 255
  v = i%
  w = v
  d = v
  IF i% = 0 OR i% = 127 OR i% = 128 OR i% = 255 THEN
    PRINT #1, v; w; d
    PRINT #1, d * 256 + w
  END IF
NEXT i%
CLOSE #1
END
