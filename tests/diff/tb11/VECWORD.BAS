10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 DIM A%(11), B%(11), C%(11)
30 N% = 7
40 FOR I% = 1 TO 11
50 A%(I%) = I% - 6
60 B%(I%) = 6 - I%
70 NEXT I%
80 FOR I% = 1 TO 11
90 C%(I%) = (A%(I%) > B%(I%))
100 NEXT I%
110 FOR I% = 1 TO 11
120 PRINT #1, C%(I%)
130 NEXT I%
140 FOR I% = 1 TO 11
150 IF A%(I%) > B%(I%) THEN C%(I%) = A%(I%) ELSE C%(I%) = B%(I%)
160 IF A%(I%) < 0 THEN A%(I%) = -A%(I%)
170 IF A%(I%) = 2 THEN N% = N% + 1
180 NEXT I%
190 FOR I% = 1 TO 11
200 PRINT #1, A%(I%); C%(I%)
210 NEXT I%
220 PRINT #1, N%
230 CLOSE #1
240 END
