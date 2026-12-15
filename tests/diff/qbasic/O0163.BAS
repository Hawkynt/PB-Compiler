' diff: both-optimizer-modes
' O0163: removing the middle field must preserve element stride and live offsets.
TYPE Particle
  x AS INTEGER
  debugId AS LONG
  y AS INTEGER
END TYPE
DIM p(1 TO 10) AS Particle
DIM q AS Particle
FOR i% = 1 TO 10
  p(i%).x = i%
  p(i%).debugId = i% * 100
  p(i%).y = i% + 1
NEXT i%
q.x = 25
q.debugId = 99
q.y = 26
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 1 TO 10
  PRINT #1, p(i%).x; p(i%).y
NEXT i%
PRINT #1, q.x; q.y
CLOSE #1
SYSTEM
