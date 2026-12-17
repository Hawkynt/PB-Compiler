' Guarded exits must retain their output, result and continuation.
DECLARE SUB Work(n%)
DECLARE FUNCTION Score%(n%)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = -1 TO 2
  CALL Work(i%)
  PRINT #1, Score%(i%)
NEXT i%
CLOSE #1
END
SUB Work(n%)
  IF n% < 0 THEN EXIT SUB
  IF n% = 0 THEN EXIT SUB
  PRINT #1, "body"; n%
END SUB
FUNCTION Score%(n%)
  Score% = -1
  IF n% < 0 THEN EXIT FUNCTION
  Score% = 0
  IF n% = 0 THEN EXIT FUNCTION
  Score% = n% + 10
END FUNCTION
