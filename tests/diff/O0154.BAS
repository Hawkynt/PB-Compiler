' O0154: packed search must agree with the byte-at-a-time oracle.
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DIM h$, n$, p%, i%
FOR i% = 1 TO 8
  READ h$, n$, p%
  PRINT #1, INSTR(p%, h$, n$); INSTR(p%, h$, "x")
NEXT i%
h$ = CHR$(128) + CHR$(0) + CHR$(1) + CHR$(255)
n$ = CHR$(0)
PRINT #1, INSTR(h$, n$)
h$ = "   x "
PRINT #1, "["; LTRIM$(h$); "]"
h$ = "    "
PRINT #1, "["; LTRIM$(h$); "]"
h$ = " x"
PRINT #1, "["; LTRIM$(h$); "]"
DIM z AS ASCIIZ * 6
z = "abcde"
PRINT #1, LEN(z)
z = "ab"
PRINT #1, LEN(z)
z = ""
PRINT #1, LEN(z)
DIM a(1 TO 5) AS BYTE
a(1) = 1 : a(2) = 200 : a(3) = 201 : a(4) = 200 : a(5) = 255
ARRAY SCAN a(1), = 200, TO p%
PRINT #1, p%
ARRAY SCAN a(3) FOR 3, = 200, TO p%
PRINT #1, p%
ARRAY SCAN a(1), = 255, TO p%
PRINT #1, p%
ARRAY SCAN a(1), = 0, TO p%
PRINT #1, p%
ARRAY SCAN a(1), > 200, TO p%
PRINT #1, p%
CLOSE #1
END
DATA "xxy","x",1, "ax","x",1, "abx","x",1, "abc","x",1
DATA "xx","x",2, "xx","x",3, "axaxab","xab",1, "","x",1
