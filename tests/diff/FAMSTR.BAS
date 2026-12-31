10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 A$ = "The quick brown fox"
30 N% = LEN(A$)
40 PRINT #1, "["; LEFT$(A$, 3); "]["; LEFT$(A$, 0); "]["; LEFT$(A$, 99); "]"
50 PRINT #1, "["; RIGHT$(A$, 3); "]["; RIGHT$(A$, 0); "]["; RIGHT$(A$, 99); "]"
60 PRINT #1, "["; MID$(A$, 5, 5); "]["; MID$(A$, 17); "]["; MID$(A$, 5, 0); "]"
70 PRINT #1, "["; MID$(A$, N%); "]["; MID$(A$, N% + 1); "]["; MID$(A$, 99, 2); "]["; MID$(A$, 17, 99); "]"
80 PRINT #1, INSTR(A$, "q"); INSTR(A$, "Q"); INSTR(A$, "o"); INSTR(14, A$, "o"); INSTR(19, A$, "x"); INSTR(20, A$, "x")
90 E$ = ""
100 PRINT #1, INSTR(E$, "a"); INSTR(A$, "The quick brown fox jumps")
110 B$ = A$
120 MID$(B$, 5, 5) = "slow!"
130 PRINT #1, B$
140 MID$(B$, 17) = "wolves"
150 PRINT #1, B$
160 MID$(B$, 1, 2) = "ABCDEF"
170 MID$(B$, 4, 9) = "-"
180 PRINT #1, B$; LEN(B$)
190 PRINT #1, "["; SPACE$(3); "]["; SPACE$(0); "]["; STRING$(4, "xy"); "]["; STRING$(3, 65); "]["; STRING$(0, 66); "]"
200 PRINT #1, ASC("A"); ASC("zebra"); ASC(CHR$(200)); LEN(CHR$(0)); CHR$(72); CHR$(105)
240 PRINT #1, "a" < "b"; "a" < "B"; "ab" < "abc"; "" < " "; "abc" = "ABC"; "b" > "abc"
250 C$ = ""
260 FOR I% = N% TO 1 STEP -1
270 C$ = C$ + MID$(A$, I%, 1)
280 NEXT I%
290 PRINT #1, C$; LEN(C$ + A$)
310 PRINT #1, LEFT$(RIGHT$(MID$(A$, 5, 11), 7), 3) + "|" + MID$(A$, 2, 1)
320 CLOSE #1
330 END
