$ERROR BOUNDS ON
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DIM A%(0 TO 99)
S& = 0
FOR N% = 97 TO 101
  IF N% <= 99 THEN
    FOR I% = 0 TO N%
      A%(I%) = I%
      S& = S& + A%(I%)
    NEXT I%
  END IF
NEXT N%
PRINT #1, S&
FOR X% = -2 TO 2
  FOR Y% = -2 TO 2
    FOR Z% = -2 TO 2
      IF X% < Y% THEN
        IF Y% <= Z% THEN
          IF X% < Z% THEN PRINT #1, X%; Y%; Z%
        END IF
      END IF
    NEXT Z%
  NEXT Y%
NEXT X%
CLOSE #1
END
