' @title: Bit intrinsics (POPCNT, LZCNT, PDEP, BSWAP, ...)
' @desc:  Counts, deposit/extract and byte swap at the argument's own width; each call becomes a word-UNION helper hoisted ahead of its statement.
DIM b AS INT8, w AS WORD, q AS QWORD
b = -1
w = &H1234
q = &HF0F0F0F0F0F0F0F0
PRINT POPCNT(b); LZCNT(w); TZCNT(q)
PRINT HEX$(BSWAP(w)); " "; HEX$(PDEP(&HFF, w)); " "; HEX$(PEXT(q, &HFF00&))
