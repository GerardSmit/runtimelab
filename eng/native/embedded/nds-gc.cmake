# ARM9 defaults in KiB, also used by the 32-bit host collector tests.
include("${CMAKE_CURRENT_LIST_DIR}/gcsettings.cmake")
naot_embedded_gc_defaults(512 128 128 256 1536)
