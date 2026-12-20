' @title: NOINLINE / FORCEINLINE
' @desc:  Inlining hints for the optimizer, which inlines below the source level; the decompilation drops both modifiers.
FUNCTION Keep(BYVAL x AS INTEGER) AS INTEGER NOINLINE
  Keep = x + 1
END FUNCTION
FUNCTION Hot(BYVAL x AS INTEGER) AS INTEGER FORCEINLINE
  Hot = x * 2
END FUNCTION
DIM n AS INTEGER
n = 5
PRINT Keep(n); Hot(n)
