5 REM O0075: exact binary-scale chains and accumulators; non-dyadic twin.
10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 X! = 0
30 Y! = 0
40 FOR I% = 1 TO 20
50 X! = X! + 0.25
60 Y! = Y! + 0.01
70 PRINT #1, X!; STR$(X!)
80 PRINT #1, (I% * 0.25 + 0.5) / 2
90 PRINT #1, INT(X!); CINT(X!)
100 NEXT I%
110 PRINT #1, X!; Y!
120 CLOSE #1
130 END
