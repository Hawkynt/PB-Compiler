' O0110: runtime affine values that are compared, printed and carried out of
' the loop, not only stored. Coefficients come from DATA; STEP loops, negative
' steps, an early EXIT and a zero-trip loop keep their counters' final values.
DIM b AS INTEGER, k AS INTEGER, s AS INTEGER, t AS INTEGER, st AS INTEGER
DIM i AS INTEGER, j AS INTEGER, c AS INTEGER, n AS INTEGER
DIM bl AS LONG, kl AS LONG, il AS LONG, jl AS LONG, sl AS LONG, tl AS LONG
OPEN "RESULT.TXT" FOR OUTPUT AS #1
READ b, k, s, t, st, sl, tl
bl = b
kl = k
n = 0
FOR i = s TO t
  j = b + i * k
  IF j > 40 THEN n = n + 1
  PRINT #1, j;
NEXT i
PRINT #1, i; j; n
FOR il = tl TO sl STEP -1
  jl = bl - il * kl * 3
  PRINT #1, jl;
  IF jl > -1470130 THEN EXIT FOR
NEXT il
PRINT #1, il; jl
FOR i = s TO t * 4 STEP st
  j = b * 10 + i * k * 9
  PRINT #1, j;
NEXT i
PRINT #1, i; j
FOR i = t TO s STEP -st
  j = b - i * k
  c = t + i * k
  PRINT #1, j; c;
NEXT i
PRINT #1, i; j; c
FOR i = t TO s
  j = b + i * k
  PRINT #1, j;
NEXT i
PRINT #1, i; j
CLOSE #1
DATA 5, 7, 2, 9, 3, 70002, 70009
END
