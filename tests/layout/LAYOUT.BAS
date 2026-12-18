' @scenario HotDiamondFallthrough
' @profile block Work 0 101
' @profile block Work 1 1
' @profile block Work 2 100
' @profile block Work 3 101
' @profile edge Work 0 1 1
' @profile edge Work 0 2 100
' @profile edge Work 1 3 1
' @profile edge Work 2 3 100
' @startup block Work 0 1
' @startup block Work 2 1
' @trace Work 0
' @trace Work 2
' @trace Work 3
' @assert hot-pages-at-most 2
' @assert weighted-fallthrough-ratio-at-least 0.90
' @assert weighted-branch-distance-less-than-unoptimized
DECLARE FUNCTION Work%()
PRINT Work%()
END
