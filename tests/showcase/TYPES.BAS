' PB 3.6 showcase: Layout, results and generic types
' @feature Bit-fields, ALIGN, PACKED and SIZE layouts, overlapping AT fields, a generic TYPE and a
'   generic FUNCTION, Outcome OF T with PROPAGATE, a nullable INTEGER, and an
'   INT128.
' @lifting The layout features become explicit layouts: bit-fields share one hidden BYTE read with AND
'   and \ and written read-modify-write, ALIGN and SIZE add padding fields, and the AT views
'   become a UNION of two TYPEs. Each generic instantiation becomes a concrete TYPE or FUNCTION
'   (Stack_Long, Larger_Single); the call with constant arguments is folded. Outcome and
'   nullable values become small TYPEs, and PROPAGATE(Parse(s)) becomes an explicit check that returns the
'   error early. The INT128 becomes a UNION of eight WORDs, its + and - become generated SUBs on
'   those words (pbWAdd128, pbWSub128), and small = big reads the UNION's LONG view.

TYPE StatusReg
  Mode    AS BIT * 3
  Enabled AS BIT
  Level   AS BIT * 4
END TYPE
TYPE Header ALIGN 4
  tag    AS BYTE
  length AS LONG
  flags  AS INTEGER
END TYPE
TYPE Packet PACKED
  kind AS BYTE
  size AS INTEGER
END TYPE
TYPE Slot SIZE 16
  id AS LONG
END TYPE
TYPE RegView
  whole AS LONG
  lo    AS INTEGER AT 0
  hi    AS INTEGER AT 2
END TYPE
TYPE Stack OF T
  items(1 TO 8) AS T
  top AS INTEGER
  SUB Push(BYVAL v AS T)
    THIS.top = THIS.top + 1
    THIS.items(THIS.top) = v
  END SUB
  FUNCTION Pop() AS T
    Pop = THIS.items(THIS.top)
    THIS.top = THIS.top - 1
  END FUNCTION
END TYPE
FUNCTION Larger OF T AS NUMERIC (BYVAL a AS T, BYVAL b AS T) AS T
  Larger = a
  IF b > a THEN Larger = b
END FUNCTION
FUNCTION Parse(BYVAL s AS STRING) AS Outcome OF LONG
  IF LEN(s) = 0 THEN
    Parse.ErrorCode = 5
  ELSE
    Parse.Value = VAL(s)
  END IF
END FUNCTION
FUNCTION DoubleIt(BYVAL s AS STRING) AS Outcome OF LONG
  DoubleIt.Value = PROPAGATE(Parse(s)) * 2
END FUNCTION

DIM r AS StatusReg
r.Mode = 5: r.Enabled = 1: r.Level = 12
PRINT r.Mode; r.Enabled; r.Level; LEN(r)
r.Mode = 2
PRINT r.Mode; r.Enabled; r.Level
DIM h AS Header
h.length = 99
DIM pk AS Packet, sl AS Slot
PRINT LEN(h); h.length; LEN(pk); LEN(sl)
DIM v AS RegView
v.whole = &H00050003
PRINT v.lo; v.hi
DIM s AS Stack OF LONG
s.Push(100000): s.Push(7)
PRINT s.Pop(); s.Pop()
PRINT Larger(3, 9); Larger(2.5, 1.5)
DIM o AS Outcome OF LONG
o = DoubleIt("21")
PRINT o.Value; o.ErrorCode
o = DoubleIt("")
PRINT o.ErrorCode
DIM age AS INTEGER?
age = 30
PRINT age ?? -1; age + 1
age = NOTHING
PRINT age ?? -1; age.HasValue
age = 4
PRINT age.Value * 2; age.HasValue
DIM big AS INT128, small AS LONG
big = 2000000000
big = big + big
big = big - 1999999999
small = big
PRINT small
