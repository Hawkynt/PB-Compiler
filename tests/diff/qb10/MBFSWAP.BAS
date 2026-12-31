10 OPEN "RESULT.TXT" FOR OUTPUT AS #1
20 REM SWAP of single and double cells, which hold Microsoft Binary Format
30 DIM D#(3), S!(3)
40 D#(1) = 1.5: D#(2) = -3: S!(1) = .25: S!(2) = 7
50 SWAP D#(1), D#(2)
60 SWAP S!(1), S!(2)
70 A# = 5: B# = 6: E! = 7: F! = 8
80 SWAP A#, B#: SWAP E!, F!: SWAP A#, A#
90 PRINT #1, D#(1); D#(2); S!(1); S!(2); A#; B#; E!; F!
100 CLOSE #1
110 END
