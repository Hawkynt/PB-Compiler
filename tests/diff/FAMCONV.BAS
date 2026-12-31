10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 PRINT #1, "["; STR$(0); "]["; STR$(-7); "]["; STR$(12.5); "]["; STR$(32767); "]"
30 PRINT #1, VAL("42"); VAL("  -17 apples"); VAL("3.5e2"); VAL("abc"); VAL(""); VAL(".5")
40 PRINT #1, HEX$(0); " "; HEX$(4095); " "; OCT$(64); " "; HEX$(-2)
50 PRINT #1, CVI(MKI$(-12345)); LEN(MKI$(1)); LEN(MKS$(1)); LEN(MKD$(1)); CVS(MKS$(1.5)); CVD(MKD$(-.125))
60 PRINT #1, MID$(STR$(100), 2); LEN(STR$(-7))
70 CLOSE #1
80 END
