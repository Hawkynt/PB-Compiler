' O0090: low-word demand must not lose carries, borrows or product bits.
$OPTIMIZE SPEED
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i& = 32760 TO 32775
  a% = (i& + 7&) AND 32767&
  b% = (i& * 3&) AND 32767&
  c% = (i& - 32770&) AND 32767&
  PRINT #1, a%; b%; c%
NEXT i&
CLOSE #1
END
