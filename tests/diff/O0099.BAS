' O0099: scattered membership, the same predicate as an OR chain and its complement.
' Exercise every member, the holes and both sides of the normalized window.
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = -10 TO 35
  SELECT CASE i%
  CASE -4, -2, 1, 4
    PRINT #1, "M"
  CASE ELSE
    PRINT #1, "N"
  END SELECT
  IF i% = -4 OR i% = -2 OR i% = 1 OR i% = 4 THEN PRINT #1, "M" ELSE PRINT #1, "N"
  IF i% <> -4 AND i% <> -2 AND i% <> 1 AND i% <> 4 THEN PRINT #1, "N" ELSE PRINT #1, "M"
NEXT i%
CLOSE #1
END
