' ON ERROR RESUME NEXT of the module body, with the error in a procedure (#965).
OPEN "RESULT.TXT" FOR OUTPUT AS #1
ON ERROR RESUME NEXT
Fails 2
PRINT #1, "after"; ERR
CLOSE #1
END

SUB Fails(BYVAL n%)
  ERROR 5
  PRINT #1, "still in the SUB"; n%; ERR
END SUB
