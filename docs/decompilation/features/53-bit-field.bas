' @title: TYPE bit-field members
' @desc:  AS BIT * n packs fields densely into hidden $bits containers (BYTE/WORD up to 16 bits, DWORD/QWORD for wider fields, spelled QUAD in the PB 3.5 decompilation); each write is a mask-preserving read-modify-write.
TYPE StatusReg
  Mode    AS BIT * 3
  Enabled AS BIT
  Level   AS BIT * 4
END TYPE
DIM r AS StatusReg
r.Mode = 5
r.Level = 12
PRINT r.Mode
PRINT r.Level
TYPE Stamp
  Ticks AS BIT * 33
  Flag  AS BIT
END TYPE
DIM s AS Stamp
s.Ticks = 4294967301
s.Flag = 1
PRINT s.Ticks
