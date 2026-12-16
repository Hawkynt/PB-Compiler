' O0098: two dense windows, sparse outliers, holes, and a wide word boundary.
OPEN "RESULT.TXT" FOR OUTPUT AS #1
FOR i% = 1 TO 45
  READ hi%, lo%
  x& = hi% * 1000& + lo%
  SELECT CASE x&
  CASE -8&
    PRINT #1, "arm0"
  CASE -7&
    PRINT #1, "arm1"
  CASE -6&
    PRINT #1, "arm2"
  CASE -5&
    PRINT #1, "arm3"
  CASE -4&
    PRINT #1, "arm4"
  CASE -3&
    PRINT #1, "arm5"
  CASE -2&
    PRINT #1, "arm6"
  CASE -1&
    PRINT #1, "arm7"
  CASE 1&
    PRINT #1, "arm8"
  CASE 2&
    PRINT #1, "arm9"
  CASE 3&
    PRINT #1, "arm10"
  CASE 4&
    PRINT #1, "arm11"
  CASE 5&
    PRINT #1, "arm12"
  CASE 6&
    PRINT #1, "arm13"
  CASE 7&
    PRINT #1, "arm14"
  CASE 8&
    PRINT #1, "arm15"
  CASE 9&
    PRINT #1, "arm16"
  CASE 65528&
    PRINT #1, "arm17"
  CASE 65529&
    PRINT #1, "arm18"
  CASE 65530&
    PRINT #1, "arm19"
  CASE 65531&
    PRINT #1, "arm20"
  CASE 65532&
    PRINT #1, "arm21"
  CASE 65533&
    PRINT #1, "arm22"
  CASE 65535&
    PRINT #1, "arm23"
  CASE 65536&
    PRINT #1, "arm24"
  CASE 65537&
    PRINT #1, "arm25"
  CASE 65538&
    PRINT #1, "arm26"
  CASE 65539&
    PRINT #1, "arm27"
  CASE 65540&
    PRINT #1, "arm28"
  CASE 65541&
    PRINT #1, "arm29"
  CASE 65542&
    PRINT #1, "arm30"
  CASE 65543&
    PRINT #1, "arm31"
  CASE 65544&
    PRINT #1, "arm32"
  CASE 65545&
    PRINT #1, "arm33"
  CASE -3000&
    PRINT #1, "arm34"
  CASE 200000&
    PRINT #1, "arm35"
  CASE ELSE
    PRINT #1, "default"
  END SELECT
NEXT i%
DATA 0,-8
DATA 0,-7
DATA 0,-6
DATA 0,-5
DATA 0,-4
DATA 0,-3
DATA 0,-2
DATA 0,-1
DATA 0,1
DATA 0,2
DATA 0,3
DATA 0,4
DATA 0,5
DATA 0,6
DATA 0,7
DATA 0,8
DATA 0,9
DATA 65,528
DATA 65,529
DATA 65,530
DATA 65,531
DATA 65,532
DATA 65,533
DATA 65,535
DATA 65,536
DATA 65,537
DATA 65,538
DATA 65,539
DATA 65,540
DATA 65,541
DATA 65,542
DATA 65,543
DATA 65,544
DATA 65,545
DATA -3,0
DATA 200,0
DATA -32,-768
DATA 0,-9
DATA 0,0
DATA 0,10
DATA 65,527
DATA 65,534
DATA 65,546
DATA 131,64
DATA -131,-64
FOR i% = 1 TO 44
  READ x%
  SELECT CASE x%
  CASE -8
    PRINT #1, "word0"
  CASE -7
    PRINT #1, "word1"
  CASE -6
    PRINT #1, "word2"
  CASE -5
    PRINT #1, "word3"
  CASE -4
    PRINT #1, "word4"
  CASE -3
    PRINT #1, "word5"
  CASE -2
    PRINT #1, "word6"
  CASE -1
    PRINT #1, "word7"
  CASE 1
    PRINT #1, "word8"
  CASE 2
    PRINT #1, "word9"
  CASE 3
    PRINT #1, "word10"
  CASE 4
    PRINT #1, "word11"
  CASE 5
    PRINT #1, "word12"
  CASE 6
    PRINT #1, "word13"
  CASE 7
    PRINT #1, "word14"
  CASE 8
    PRINT #1, "word15"
  CASE 9
    PRINT #1, "word16"
  CASE 1024
    PRINT #1, "word17"
  CASE 1025
    PRINT #1, "word18"
  CASE 1026
    PRINT #1, "word19"
  CASE 1027
    PRINT #1, "word20"
  CASE 1028
    PRINT #1, "word21"
  CASE 1029
    PRINT #1, "word22"
  CASE 1031
    PRINT #1, "word23"
  CASE 1032
    PRINT #1, "word24"
  CASE 1033
    PRINT #1, "word25"
  CASE 1034
    PRINT #1, "word26"
  CASE 1035
    PRINT #1, "word27"
  CASE 1036
    PRINT #1, "word28"
  CASE 1037
    PRINT #1, "word29"
  CASE 1038
    PRINT #1, "word30"
  CASE 1039
    PRINT #1, "word31"
  CASE 1040
    PRINT #1, "word32"
  CASE 1041
    PRINT #1, "word33"
  CASE -3000
    PRINT #1, "word34"
  CASE 3000
    PRINT #1, "word35"
  CASE ELSE
    PRINT #1, "word default"
  END SELECT
NEXT i%
DATA -8
DATA -7
DATA -6
DATA -5
DATA -4
DATA -3
DATA -2
DATA -1
DATA 1
DATA 2
DATA 3
DATA 4
DATA 5
DATA 6
DATA 7
DATA 8
DATA 9
DATA 1024
DATA 1025
DATA 1026
DATA 1027
DATA 1028
DATA 1029
DATA 1031
DATA 1032
DATA 1033
DATA 1034
DATA 1035
DATA 1036
DATA 1037
DATA 1038
DATA 1039
DATA 1040
DATA 1041
DATA -3000
DATA 3000
DATA -32768
DATA -9
DATA 0
DATA 10
DATA 1023
DATA 1030
DATA 1042
DATA 32767
CLOSE #1
END
