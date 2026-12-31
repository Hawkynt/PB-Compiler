10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 READ A%, B!, C#, D$
30 PRINT #1, A%; B!; C#; "["; D$; "]"
40 REM blanks around an unquoted item go, blanks inside it and in quotes stay
50 FOR I% = 1 TO 5
60 READ A$
70 PRINT #1, "["; A$; "]"; LEN(A$)
80 NEXT I%
90 REM the same item read as a string and as a number
100 RESTORE 300
110 READ A$, B$
120 RESTORE 300
130 READ A!, B!
140 PRINT #1, "["; A$; "]["; B$; "]"; A!; B!
150 REM a number is converted to the type of the variable
160 READ A%, B%, C#
170 PRINT #1, A%; B%; C#
180 RESTORE
190 READ Z%
200 PRINT #1, Z%
210 REM the list runs on over lines and statements that are no DATA
220 RESTORE 320
230 T% = 0
240 READ V%
250 IF V% < 0 THEN 270
260 T% = T% + V%: GOTO 240
270 PRINT #1, T%; V%
280 DATA 12, -.5, 1.25D2, plain
290 DATA   two words  , "  quoted, with comma  ", "a:b", , last
300 DATA 1.5E3, -7
310 DATA 2.6, -2.6, 100000
320 DATA 1, 2, 3
330 Y% = 5
340 DATA 4
350 DATA 5, -1
360 PRINT #1, Y%
370 CLOSE #1
380 END
