10 REM LONG and its built-ins arrive with QB 4.0: before it CLNG, CVL and MKL$ are plain names.
20 OPEN "RESULT.TXT" FOR OUTPUT AS #1
30 CLNG = 3: CVL = 4: MKL$ = "M"
40 PRINT #1, CLNG + CVL; CLNG * CVL; MKL$
50 CVL = CVL + 1: MKL$ = MKL$ + "K"
60 PRINT #1, CVL; MKL$; LEN(MKL$)
70 CLOSE #1
80 END
