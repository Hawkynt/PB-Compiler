' O0107: predecessor-specific scalar comparison and work in a join
OPEN "RESULT.TXT" FOR OUTPUT AS #9
FOR i% = 0 TO 2
  IF i% = 0 THEN
    mode% = 1
  ELSE
    mode% = 3
  END IF
  v% = mode% + 2
  IF v% = 3 THEN
    PRINT #9, "yes"; v%; i% + 7
  ELSE
    PRINT #9, "no"; v%; i% + 7
  END IF
NEXT i%
CLOSE #9
END
