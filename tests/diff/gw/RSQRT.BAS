5 REM @diff-optimizer both
10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 A! = 1
30 B# = 1
40 FOR I% = 1 TO 4
50 X% = 8 * (1! / SQR(A!))
60 Y% = 8 * (1# / SQR(B#))
70 PRINT #1, X%; Y%
80 A! = A! * 4
90 B# = B# * 4
100 NEXT I%
110 CLOSE #1
120 SYSTEM
