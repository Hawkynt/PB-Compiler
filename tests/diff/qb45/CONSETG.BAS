' Repeated foreground requests must preserve the color used by drawing.
SCREEN 13
COLOR 6:COLOR 6
PSET (1,1)
COLOR 7:COLOR 7
PSET (2,2)
OPEN "RESULT.TXT" FOR OUTPUT AS #1
PRINT #1, POINT(1,1); POINT(2,2)
CLOSE #1
SYSTEM
