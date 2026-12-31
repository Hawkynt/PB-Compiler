10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 DIM A%(3, 4), B!(2, 2, 2), C$(5), D#(12), N%(10)
30 FOR I% = 0 TO 3
40 FOR J% = 0 TO 4
50 A%(I%, J%) = I% * 10 + J%
60 NEXT J%
70 NEXT I%
80 FOR J% = 4 TO 0 STEP -1
90 PRINT #1, A%(0, J%); A%(1, J%); A%(2, J%); A%(3, J%)
100 NEXT J%
110 PRINT #1, A%(A%(0, 1), A%(0, 2)); A%(3, A%(0, 0) + 1)
120 FOR I% = 0 TO 2
130 FOR J% = 0 TO 2
140 FOR K% = 0 TO 2
150 B!(I%, J%, K%) = I% + J% / 2 + K% / 4
160 NEXT K%
170 NEXT J%
180 NEXT I%
190 PRINT #1, B!(0, 0, 0); B!(0, 0, 1); B!(0, 1, 0); B!(1, 0, 0); B!(2, 2, 2)
210 FOR I% = 0 TO 10
220 N%(I%) = I% * I%
230 NEXT I%
240 PRINT #1, N%(0); N%(5); N%(10)
250 REM a subscript with a fraction is rounded, a half by the rule of the dialect
260 X! = 1.25
270 PRINT #1, N%(X!); N%(X! + .5); N%(X! + .25); N%(X! + 1.25)
280 D#(0) = .1
290 FOR I% = 1 TO 12
300 D#(I%) = D#(I% - 1) + I%
310 NEXT I%
320 PRINT #1, D#(1) - D#(0); D#(12) - D#(11)
330 FOR I% = 0 TO 5
340 READ C$(I%)
350 NEXT I%
360 FOR I% = 0 TO 4
370 FOR J% = I% + 1 TO 5
380 IF C$(J%) < C$(I%) THEN SWAP C$(I%), C$(J%)
390 NEXT J%
400 NEXT I%
410 FOR I% = 0 TO 5
420 PRINT #1, C$(I%); "/";
430 NEXT I%
440 PRINT #1, ""
450 C$(2) = C$(2) + C$(0) + C$(2)
460 C$(0) = C$(2)
470 C$(2) = ""
480 PRINT #1, C$(0); LEN(C$(2)); C$(1)
490 SWAP A%(0, 0), A%(3, 4)
500 SWAP D#(1), D#(2)
510 PRINT #1, A%(0, 0); A%(3, 4); D#(1) > D#(2)
520 DATA pear, Apple, fig, "a b", apple, figs
530 CLOSE #1
540 END
