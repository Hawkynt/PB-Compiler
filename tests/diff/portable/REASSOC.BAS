10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 FOR I% = 1 TO 3
30 A% = I%
40 B% = I% + 2
50 C% = I% + 4
60 PRINT #1, (A% + B%) + C%
70 PRINT #1, A% + (B% + C%)
80 PRINT #1, 1 + (B% + A%)
90 PRINT #1, (A% + B%) + 1
100 PRINT #1, (A% * B%) * C%
110 PRINT #1, C% * (B% * A%)
120 PRINT #1, (A% XOR B%) XOR C%
130 PRINT #1, A% XOR (B% XOR C%)
140 NEXT I%
150 CLOSE #1
160 END
