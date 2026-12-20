' @title: Interpolated strings
' @desc:  `$"...{expr}..."` lowers to literal + LTRIM$(STR$)/USING$ concatenation (a number has no leading space).
DIM N AS INTEGER
N = 42
DIM S AS STRING
S = $"n={N} hex={HEX$(N)}"
PRINT S
