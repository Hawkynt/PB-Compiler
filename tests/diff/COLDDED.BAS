' O0391: two identical cleanup arms and a normal path.
10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 FOR I% = 0 TO 2
30 A% = I%
40 B% = I% - 1
50 IF A% = 0 THEN 100
60 IF B% = 0 THEN 120
70 PRINT #1, "normal"
80 GOTO 140
100 PRINT #1, "cleanup"
110 GOTO 140
120 PRINT #1, "cleanup"
130 GOTO 140
140 NEXT I%
150 CLOSE #1
160 END
