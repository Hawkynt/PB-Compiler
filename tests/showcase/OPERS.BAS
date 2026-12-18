' PB 3.6 showcase: Expressions and operators
' @feature Compound assignment, the short-circuit IF() ternary, ANDALSO / ORELSE, the shift, rotate and
'   bitwise-OR operators (including their compound forms), scaled pointer arithmetic and the
'   from-end index.
' @lifting Compound assignments expand to n = n OP value. A ternary or a short-circuit operator becomes
'   an IF block that computes a temporary, so only the taken operand runs - the [eval] markers
'   print the same. Shift and rotate operators become PB 3.5's SHIFT and ROTATE statements on a
'   temporary; >> on a signed value shifts its complement to keep the sign. p +* 2 becomes p + 2
'   * 2 (the element size), and a(^1) becomes a(UBOUND(a) - 1 + 1).

FUNCTION Noisy(BYVAL v AS INTEGER) AS INTEGER
  PRINT "[eval"; v; "]";
  Noisy = v
END FUNCTION
DIM n AS INTEGER
DIM s AS STRING
DIM k AS INTEGER
n = 10
n += 5: n -= 3: n *= 4: n \= 6
PRINT n;
n ^= 2: PRINT n;
n /= 4: PRINT n
s = "pb": s &= "36": PRINT s
' short-circuit ternary: only the taken branch runs
k = IF(n > 10, Noisy(1), Noisy(2))
PRINT k
' ANDALSO / ORELSE skip the right operand when the left decides
k = 0
PRINT (k <> 0) ANDALSO (100 \ k > 1)
PRINT (k = 0) ORELSE (Noisy(3) > 0)
PRINT (k = 0) ANDALSO (Noisy(4) > 0)
' shift / rotate / bitwise OR at the operand's width
n = -16
PRINT n << 1; n >> 2; n >>> 12; &H1 <<> 1; &H1 <>> 1; 5 | 2
n = 1: n <<= 4: PRINT n;
n <<<= 1: PRINT n;
n >>= 1: PRINT n;
n |= 1: PRINT n
' scaled pointer arithmetic steps by element size
DIM a(3) AS INTEGER
DIM p AS INTEGER PTR
a(0) = 10: a(1) = 20: a(2) = 30: a(3) = 40
p = VARPTR32(a(0))
p = p +* 2: PRINT @p;
p = p -* 1: PRINT @p
' from-end index: ^1 is the last element
PRINT a(^1); a(^2)
