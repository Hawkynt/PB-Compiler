' O0071: exercise far-array stores and runtime string concatenation.
DIM DYNAMIC a%(0 TO 7)
a%(0) = 17
a%(1) = 25
OPEN "SEG.TXT" FOR OUTPUT AS #1
PRINT #1, "b"
PRINT #1, "a"
CLOSE #1
OPEN "SEG.TXT" FOR INPUT AS #1
LINE INPUT #1, b$
LINE INPUT #1, a$
CLOSE #1
a$ = a$ + "x"
a$ = a$ + b$
OPEN "RESULT.TXT" FOR OUTPUT AS #1
PRINT #1, a%(0) + a%(1)
PRINT #1, a$
CLOSE #1
END
