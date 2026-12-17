# GameCube uses the same libogc PAL as Wii, with its own headers and libraries.
set(NAOT_EMBEDDED_PLATFORM_DIR wii)
set(NAOT_LIBOGC_GAMECUBE 1)
include("${CMAKE_CURRENT_LIST_DIR}/wii.toolchain.cmake")
