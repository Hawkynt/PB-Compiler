10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 PRINT #1, "COLD HOT marker diagnostic"
30 FOR I% = 1 TO 20
40 PRINT #1, "HOT marker"
50 PRINT #1, "marker"
60 NEXT I%
70 PRINT #1, "diagnostic"
80 CLOSE #1
90 SYSTEM
