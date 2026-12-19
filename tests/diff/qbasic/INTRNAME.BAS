' FUNCTION, array and variable names PowerBASIC reserves for its own built-ins belong to the
' program in QuickBASIC 4 and BASIC PDS; INSTR takes its start position.
DECLARE FUNCTION MAX% (A%, B%)
DECLARE FUNCTION ROUND! (X!)
DECLARE FUNCTION REPEAT$ (N%, S$)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
PRINT #1, MAX%(3, 9); ROUND!(2.75); REPEAT$(3, "AB")
PRINT #1, INSTR(3, "ABCABC", "B"); INSTR("ABCABC", "C")
DIM TALLY(4)
TALLY(2) = 7
PRINT #1, TALLY(2); TALLY(1)
VERIFY = 5: CEIL = 6
PRINT #1, VERIFY + CEIL
CLOSE #1
SYSTEM

FUNCTION MAX% (A%, B%)
  IF A% > B% THEN MAX% = A% ELSE MAX% = B%
END FUNCTION

FUNCTION ROUND! (X!)
  ROUND! = INT(X! + .5) * 10
END FUNCTION

FUNCTION REPEAT$ (N%, S$)
  T$ = ""
  FOR I% = 1 TO N%: T$ = T$ + S$ + "-": NEXT I%
  REPEAT$ = T$
END FUNCTION
