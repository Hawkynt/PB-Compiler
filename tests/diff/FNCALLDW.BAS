' A parameterless FUNCTION's bare name assigned to a DWORD calls it: genuine PBC prints 77.
DECLARE FUNCTION Ticks() AS LONG
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DIM d AS DWORD
d = Ticks
PRINT #1, d
d = Ticks + 1
PRINT #1, d
CLOSE #1
END
FUNCTION Ticks() AS LONG
  Ticks = 77
END FUNCTION
