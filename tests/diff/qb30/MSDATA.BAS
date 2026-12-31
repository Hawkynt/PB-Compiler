10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 REM a colon outside quotes ends DATA, and the rest of the line runs
30 DATA 4, five: X% = 6
40 READ A%, B$
50 PRINT #1, A%; B$; X%
60 REM blanks inside an unquoted item stay as written
70 DATA   two   words  , a - b, 12abc
80 FOR I% = 1 TO 3
90 READ A$
100 PRINT #1, "["; A$; "]"
110 NEXT I%
120 CLOSE #1
130 END
