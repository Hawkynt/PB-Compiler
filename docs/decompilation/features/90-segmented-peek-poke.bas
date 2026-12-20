' @title: Segmented PEEK / POKE
' @desc:  POKE seg:offset / PEEK(seg:offset) use their segment for that access only: the DEF SEG is saved (pbvDefSeg), switched for the plain PEEK/POKE and restored, so the later POKE 0 still writes B800:0000.
DEF SEG = &HB800
POKE &H4000:100, 65
POKE 0, 66
DIM v AS INTEGER
v = PEEK(&H4000:100)
PRINT v
