' O0243: independent BYTE locals carried through a loop, then observed separately.
' Distinct seeds, zero trips and several updates catch cross-lane overwrites.
DECLARE SUB Blit(BYVAL seed%, BYVAL steps%)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
Blit 7, 0
Blit 7, 5
Blit 31, 8
CLOSE #1
END

SUB Blit(BYVAL seed%, BYVAL steps%)
  DIM a AS BYTE, b AS BYTE, c AS BYTE
  DIM d AS BYTE, e AS BYTE, f AS BYTE
  DIM i AS INTEGER
  a = seed%
  b = seed% + 17
  c = seed% + 31
  d = seed% + 63
  e = seed% + 127
  f = seed% + 191
  FOR i = 1 TO steps%
    a = a XOR d
    b = b XOR e
    c = c XOR f
    d = d XOR b
    e = e XOR c
    f = f XOR a
  NEXT i
  PRINT #1, a; b; c; d; e; f
END SUB
