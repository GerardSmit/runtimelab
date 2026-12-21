# ARM9 defaults in KiB, also used by the 32-bit host collector tests.
include("${CMAKE_CURRENT_LIST_DIR}/gcsettings.cmake")
naot_embedded_gc_defaults(512 128 128 256 1536)
# Keep one nursery free in the 512 KiB segment, and let the game loop offer idle frames
# once 85% of a nursery has been allocated.
naot_embedded_gc_tuning_defaults(ON ON 85)
