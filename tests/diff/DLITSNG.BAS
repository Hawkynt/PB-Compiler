' #899: a D exponent leaves a seven-digit literal SINGLE; assigning it to a DOUBLE widens it
OPEN "RESULT.TXT" FOR OUTPUT AS #1
Y# = .1D0
PRINT #1, Y#
Z# = .1#
PRINT #1, Z#
W# = 2.5D0
PRINT #1, W#
CLOSE #1
END
