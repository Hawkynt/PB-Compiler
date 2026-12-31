10 OPTION BASE 1
20 OPEN "RESULT.TXT" FOR OUTPUT AS #1
30 DIM A%(5), B$(3), C#(2, 3)
40 FOR I% = 1 TO 5
50 A%(I%) = I% * 7
60 NEXT I%
70 B$(1) = "one"
80 B$(3) = "three"
90 C#(1, 1) = 1.5
100 C#(2, 3) = -2.25
110 PRINT #1, A%(1); A%(5); B$(1); LEN(B$(2)); B$(3); C#(1, 1); C#(2, 3)
120 REM an erased array reads as zeros and empty strings
130 ERASE A%, B$
140 PRINT #1, A%(1); A%(5); LEN(B$(1)); LEN(B$(3)); C#(2, 3)
150 A%(2) = 9
160 B$(3) = "again"
170 PRINT #1, A%(1); A%(2); B$(3)
180 CLOSE #1
190 END
