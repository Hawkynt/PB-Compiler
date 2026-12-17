' Differential battery 34: O15 self-copy elision + self-compare folding must
' be invisible. rec = rec is a no-op; rec = rec compares as equal (NaN-immune).
TYPE Pt
  x AS INTEGER
  y AS INTEGER
  tag AS STRING * 4
END TYPE
TYPE NumericRec
  x AS INTEGER
  y AS LONG
END TYPE
DIM n AS NumericRec, m AS NumericRec
DIM nums(0 TO 3) AS NumericRec
DIM p AS Pt, q AS Pt
DIM grid(0 TO 3) AS Pt
OPEN "RESULT.TXT" FOR OUTPUT AS #1
p.x = 10
p.y = 20
p.tag = "ABCD"
p = p
PRINT #1, p.x; p.y; p.tag
IF p = p THEN PRINT #1, "self-eq" ELSE PRINT #1, "self-ne"
q.x = 10
q.y = 20
q.tag = "ABCD"
IF p = q THEN PRINT #1, "eq" ELSE PRINT #1, "ne"
q.y = 99
IF p = q THEN PRINT #1, "eq2" ELSE PRINT #1, "ne2"
grid(2).x = 5
grid(2) = grid(2)
PRINT #1, grid(2).x
IF grid(2) = grid(2) THEN PRINT #1, "g-eq"
' Different elements of one record array are not a self-copy.
grid(1).x = 17
grid(3).x = 29
i% = 1
j% = 3
grid(j%) = grid(i%)
PRINT #1, grid(3).x; grid(1).x
' The same element through a variable subscript retains its record bytes.
grid(j%) = grid(j%)
PRINT #1, grid(3).x
i% = 42
i% = i%
PRINT #1, i%
s! = 3.5
s! = s!
PRINT #1, s!
n.x = 7
n.y = 42
m.x = 8
m.y = 42
PRINT #1, (n = n); (n <> n)
PRINT #1, (n = m); (n <> m)
nums(1).x = 11
nums(2).x = 12
PRINT #1, (nums(1) = nums(1)); (nums(1) <> nums(1))
PRINT #1, (nums(1) = nums(2)); (nums(1) <> nums(2))
CLOSE #1
END
