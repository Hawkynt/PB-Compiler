' A parenthesized variable passed to a BYREF parameter is an expression, so the
' SUB receives a temporary copy and the caller's variable keeps its value.
OPEN "RESULT.TXT" FOR OUTPUT AS #1
DIM A!(2), B#(2), C%(2)
A!(1) = 1.5: B#(1) = 2.5: C%(1) = 3: S$ = "AB"
CALL BUMP((A!(1)), (B#(1)), (C%(1)), (S$))
PRINT #1, A!(1); B#(1); C%(1); S$
CALL BUMP(A!(1), B#(1), C%(1), S$)
PRINT #1, A!(1); B#(1); C%(1); S$
X! = .1: Y# = .1#: Z% = 1
CALL BUMP((X!), (Y#), (Z%), (S$))
PRINT #1, X!; Y#; Z%; S$
CALL BUMP(((X!)), Y#, (Z%), S$)
PRINT #1, X!; Y#; Z%; S$
CALL BUMP(X!, (Y#), Z%, (S$))
PRINT #1, X!; Y#; Z%; S$
CLOSE #1
SYSTEM

SUB BUMP (A!, B#, C%, T$) STATIC
  A! = A! * 3: B# = B# * 3: C% = C% + 1: T$ = T$ + "C"
END SUB
