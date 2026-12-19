10 REM Catalog names that are PowerBASIC's alone (and QB 4's: SEEK, CLNG, FREEFILE, UCASE$, LTRIM$)
20 REM are ordinary variable and array names here; INSTR takes its start position everywhere.
30 OPEN "RESULT.TXT" FOR OUTPUT AS #1
40 DIM TALLY(3), ROUND(2)
50 TALLY(1) = 5: ROUND(2) = 7
60 VERIFY = 2: CEIL = 3: INSTAT = 4: MIN = 1: MAX = 9
70 UCASE$ = "U": LTRIM$ = "L": BIN$ = "B"
80 SEEK = 6: CLNG = 8: FREEFILE = 10
90 PRINT #1, TALLY(1); ROUND(2); VERIFY + CEIL + INSTAT; MIN; MAX
100 PRINT #1, UCASE$; LTRIM$; BIN$; SEEK + CLNG + FREEFILE
110 PRINT #1, INSTR(3, "ABCABC", "B"); INSTR(5, "ABCABC", "C"); INSTR(7, "ABC", "A")
120 CLOSE #1
130 END
