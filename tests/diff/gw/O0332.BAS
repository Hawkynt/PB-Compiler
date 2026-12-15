10 DEF FNX%(N%) = (((N% * 3 + 5) XOR 51) * 7 + 9) MOD 26 + 65
20 DEF FNY!(N%) = (((N% + 1) / 8 + 1) * 2 + 1) / 2 + 1
30 OPEN "RESULT.TXT" FOR OUTPUT AS #1
40 FOR I% = 0 TO 15
50 PRINT #1, CHR$(FNX%(I%)); CHR$(FNX%(15 - I%));
60 PRINT #1, CHR$(64 + INT(FNY!(I%) * 8)); CHR$(64 + INT(FNY!(15 - I%) * 8));
70 NEXT I%
80 PRINT #1, ""
90 CLOSE #1
100 SYSTEM
