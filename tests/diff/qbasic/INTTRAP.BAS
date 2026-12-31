10 REM run-time errors the interpreter raises by itself, each trapped and resumed after
20 ON ERROR GOTO 200
30 OPEN "RESULT.TXT" FOR OUTPUT AS #1
40 Z% = 0: Q% = 7
50 Q% = 100 \ Z%
60 PRINT #1, "kept"; Q%
70 Q% = 100 MOD Z%
80 PRINT #1, "kept"; Q%
90 A$ = "a"
100 Q% = CVI(A$)
110 PRINT #1, "kept"; Q%
120 READ A%, B%
130 PRINT #1, A%; B%
140 DATA 1
150 GOTO 300
200 PRINT #1, "error"; ERR; "in"; ERL
210 RESUME NEXT
300 CLOSE #1
310 END
