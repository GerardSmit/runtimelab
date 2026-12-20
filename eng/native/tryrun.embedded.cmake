# NAOT-LLVM: CMake pre-configured cache for the embedded platform family, in the way of tryrun.browser.cmake.
#
# The embedded platforms (see configureembedded.cmake) share a C library without virtual memory, a dynamic linker,
# resource limits or procfs, and the configuration checks run on a build machine that cannot run their programs. This
# file answers the checks that would otherwise find the headers and functions that the SDK ships as stubs, or that
# cannot run, so that the runtime's HAVE_ switches (nativeaot/Runtime/unix/config.h.in, gc/unix/config.gc.h.in,
# minipal/minipalconfig.h.in) read the same on every embedded platform.
#
# What differs per platform is in its toolchain file (eng/native/embedded/<os>.toolchain.cmake): whether the pthreads
# wait on the clock that pthread_condattr_setclock sets, HAVE_PTHREAD_CONDATTR_SETCLOCK.
#
# gen-buildsys.sh passes this file to CMake with -C for every target OS that has a toolchain file in
# eng/native/embedded.

# No mmap and no process-wide memory barrier: the memory of the GC and of the PAL is a window that the platform
# provides (see gc/embedded/embeddedwindow.cpp), and the platforms have their own barrier (see
# minipal/embedded/minipalembedded.h).
set(HAVE_SYS_MMAN_H 0 CACHE INTERNAL "")
set(HAVE_SYS_MEMBARRIER_H 0 CACHE INTERNAL "")

# One static image, so no dynamic linker to load libraries or to ask for the module of an address.
set(HAVE_DLFCN_H 0 CACHE INTERNAL "")
set(HAVE_DLADDR 0 CACHE INTERNAL "")

# No resource limits, which newlib declares and the SDKs stub.
set(HAVE_RESOURCE_H 0 CACHE INTERNAL "")

# The checks that run a program, which cannot run on the build machine. Neither the processor number nor procfs is
# available on the embedded platforms.
set(HAVE_SCHED_GETCPU_EXITCODE 1 CACHE STRING "")
set(HAVE_PROCFS_STATM_EXITCODE 1 CACHE STRING "")
