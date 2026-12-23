10 REM An array used without DIM is created on first use, subscripts 0 to 10 per dimension.
20 OPEN "RESULT.TXT" FOR OUTPUT AS #1
30 DEF FNT(X) = X * 3
40 A(3) = 5: A(10) = 7
50 PRINT #1, A(3); A(10); A(0); FNT(2); ABS(-4)
60 B%(2, 10) = 9
70 PRINT #1, B%(2, 10); B%(10, 2)
80 C$(1) = "Q"
90 PRINT #1, C$(1); LEN(C$(0))
100 FOR I% = 0 TO 10: D(I%) = I% * 2: NEXT I%
110 PRINT #1, D(10) + D(5)
120 CLOSE #1
130 END
