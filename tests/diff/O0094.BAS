' O0094: both outcomes of an unequal conditional diamond, followed by its common continuation.
OPEN "RESULT.TXT" FOR OUTPUT AS #9
FOR i% = 0 TO 1
  IF i% = 0 THEN
    PRINT #9, "first"
    PRINT #9, "long arm"
  ELSE
    PRINT #9, "second"
  END IF
  PRINT #9, "join"
NEXT i%
CLOSE #9
END
