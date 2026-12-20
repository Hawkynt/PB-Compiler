' @title: Named delegate type
' @desc:  TYPE Name AS FUNCTION(...) AS T names a delegate type; it resolves away, so the decompilation shows a DWORD code pointer.
TYPE Comparator AS FUNCTION(BYVAL a AS LONG, BYVAL b AS LONG) AS LONG
DIM cmp AS Comparator
cmp = FUNCTION(a, b) = a - b
PRINT cmp(9, 4)
