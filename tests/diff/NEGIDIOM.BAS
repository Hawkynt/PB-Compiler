10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 FOR A% = -7 TO 7 STEP 7
30 B% = 0 - A%
40 C% = A% * -1
50 D% = -1 * A%
60 E% = -(-A%)
70 PRINT #1, A%; B%; C%; D%; E%
80 X! = A%
90 Y! = -(-X!)
100 PRINT #1, X!; Y!
110 NEXT A%
120 CLOSE #1
130 SYSTEM
