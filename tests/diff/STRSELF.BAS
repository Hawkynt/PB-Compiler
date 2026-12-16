10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 S$ = S$
30 IF S$ = S$ THEN PRINT #1, "empty"
40 S$ = "hello"
50 FOR I% = 1 TO 5
60 S$ = S$
70 NEXT I%
80 IF S$ = S$ THEN PRINT #1, S$
90 IF S$ <> S$ THEN PRINT #1, "wrong"
100 T$ = S$
110 S$ = "new"
120 PRINT #1, T$
130 PRINT #1, S$
140 S$ = CHR$(0) + "x"
150 S$ = S$
160 IF LEN(S$) = 2 THEN PRINT #1, "nul"
170 CLOSE #1
180 SYSTEM
