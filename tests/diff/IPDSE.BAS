' O0162: an overwritten input is dead; a read, conditional return or aliased read is not.
DECLARE SUB Clobber(v%)
DECLARE SUB MaybeReset(v%, BYVAL flag%)
DECLARE SUB ReadThenReset(a%, b%)
DIM x%, y%, z%
OPEN "RESULT.TXT" FOR OUTPUT AS #1
x% = 42
CALL Clobber(x%)
PRINT #1, x%
x% = 17
CALL MaybeReset(x%, 0)
PRINT #1, x%
CALL MaybeReset(x%, 1)
PRINT #1, x%
y% = 29
CALL ReadThenReset(y%, y%)
PRINT #1, y%
z% = 13
CALL Clobber(z%)
PRINT #1, z%
CLOSE #1
END

SUB Clobber(v%)
  v% = 0
END SUB

SUB MaybeReset(v%, BYVAL flag%)
  IF flag% <> 0 THEN v% = 3
END SUB

SUB ReadThenReset(a%, b%)
  a% = b% + 1
END SUB
