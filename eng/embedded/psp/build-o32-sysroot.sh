#!/usr/bin/env bash
# Builds the o32 sysroot of the PSP: pspdev's newlib, pthread-embedded and pspsdk, the crt files, the compiler-rt
# builtins, libatomic and the import stub shims, all compiled by clang. pspdev compiles its libraries with gcc for
# Sony's EABI, which clang does not support, and gcc's o32 passes a second float argument in $f13 where LLVM uses
# $f14. So everything in user mode must come from clang. pspdev's psp-as assembles clang's output, so that the
# Allegrex and VFPU instructions keep working. The compiler wrappers load the ExpandI64Shifts pass plugin (see
# ExpandI64Shifts.cpp), which the script builds first, so that these libraries and the runtime get the same 64-bit
# shifts. See docs/workflow/building/coreclr/nativeaot-llvm-psp.md.
#
# PSPDEV is the pspdev installation, for its binutils, gcc as the link driver and the stub NIDs. The sources go to
# PSP_O32_SRC (<sysroot>/build/src by default). clang and the LLVM tools come from LLVM_BIN, or else from the PATH;
# the plugin also needs llvm-config and the LLVM headers.
#
# Usage: build-o32-sysroot.sh <sysroot> [step...]
# Steps: fetch host plugin wrappers selftest newlib pthread pspsdk shims crt builtins atomic support specs dist
#
# The dist step writes <sysroot>/dist, which the runtime package of the PSP carries: the libraries and headers of the
# sysroot with their licenses, and this script. From a copy of dist/psp, "dist/build-o32-sysroot.sh <copy> plugin
# wrappers selftest prxgen specs" makes a sysroot in a few seconds, without building the libraries again. The console
# targets of the MSBuild SDK do that.
set -euo pipefail

if [[ $# -lt 1 ]]; then
	echo "usage: $0 <sysroot> [step...]" >&2
	exit 1
fi
if [[ -z "${PSPDEV:-}" ]]; then
	echo "error: set PSPDEV to the pspdev installation." >&2
	exit 1
fi
if [[ -n "${LLVM_BIN:-}" ]]; then
	llvm_bin="$LLVM_BIN"
elif clang="$(command -v clang)"; then
	llvm_bin="$(dirname "$clang")"
else
	echo "error: clang was not found. Set LLVM_BIN to the directory of clang and the LLVM tools." >&2
	exit 1
fi

here="$(cd "$(dirname "$0")" && pwd -P)/o32"
mkdir -p "$1"
O32="$(cd "$1" && pwd -P)"
B="$O32/build"
SRC="${PSP_O32_SRC:-$B/src}"
SYS="$O32/psp"
CLANG="$llvm_bin/clang"
if [[ "$(uname)" == Darwin ]]; then
	PLUGIN="$O32/lib/ExpandI64Shifts.dylib"
else
	PLUGIN="$O32/lib/ExpandI64Shifts.so"
fi
CC32="$O32/bin/psp-o32-clang"
CXX32="$O32/bin/psp-o32-clang++"
JOBS="${JOBS:-4}"
export PATH="$O32/host/bin:$PSPDEV/bin:$PATH"

# The commits that pspdev builds, so that the headers and stub NIDs match its installation.
NEWLIB_REV=2a0f1a4496dca7369475764b7955b30ada3df773
PTHREAD_REV=47a5f4d2504810f5f61750e06abcc0e5c28b7962
PSPSDK_REV=6958d673dc3f52e90c52e8f45ab079ec2941a04a
LLVM_TAG=llvmorg-23.1.7
# The autotools that pspsdk needs when the build machine has none (macOS, which has bash 3), as tarballs of
# ftp.gnu.org, and their SHA-256 hashes.
GNU_TARBALLS="m4-1.4.19 autoconf-2.72 automake-1.17"
gnu_sha256() {
	case "$1" in
	m4-1.4.19) echo 63aede5c6d33b6d9b13511cd0be2cac046f2e70fd0a07aa9573a04a82783af96 ;;
	autoconf-2.72) echo ba885c1319578d6c94d46e9b0dceb4014caafe2490e437a0dbca3f270a223f5a ;;
	automake-1.17) echo 8920c1fc411e13b90bf704ef9db6f29d540e76d232cb3b2c9f4dc4cc599bd990 ;;
	esac
}

log() { printf '== %s\n' "$*"; }

fetch_rev() { # repo-url dir rev
	[ -d "$2/.git" ] && [ "$(git -C "$2" rev-parse HEAD)" = "$3" ] && return
	mkdir -p "$2"
	git -C "$2" init -q
	git -C "$2" remote add origin "$1" 2>/dev/null || true
	git -C "$2" fetch -q --depth 1 origin "$3"
	git -C "$2" checkout -q FETCH_HEAD
}

step_fetch() {
	log "fetch sources"
	fetch_rev https://github.com/pspdev/newlib.git "$SRC/newlib" $NEWLIB_REV
	fetch_rev https://github.com/pspdev/pthread-embedded.git "$SRC/pthread-embedded" $PTHREAD_REV
	fetch_rev https://github.com/pspdev/pspsdk.git "$SRC/pspsdk" $PSPSDK_REV
	if [ ! -d "$SRC/llvm-project/compiler-rt/lib/builtins" ]; then
		mkdir -p "$SRC/llvm-project"
		git -C "$SRC/llvm-project" init -q
		git -C "$SRC/llvm-project" remote add origin https://github.com/llvm/llvm-project.git
		git -C "$SRC/llvm-project" sparse-checkout set --no-cone compiler-rt/lib/builtins compiler-rt/LICENSE.TXT
		git -C "$SRC/llvm-project" fetch -q --depth 1 --filter=blob:none origin "refs/tags/$LLVM_TAG"
		git -C "$SRC/llvm-project" checkout -q FETCH_HEAD
	fi
	if ! command -v autoreconf >/dev/null; then
		mkdir -p "$SRC/gnu"
		for t in $GNU_TARBALLS; do
			[ -f "$SRC/gnu/$t.tar.xz" ] || curl -sSfL -o "$SRC/gnu/$t.tar.xz" "https://ftp.gnu.org/gnu/${t%%-[0-9]*}/$t.tar.xz"
		done
		verify_gnu
	fi
}

# The tarballs are built and run on the build machine, so check them against the hashes of the releases.
verify_gnu() {
	local sha256 t
	if command -v sha256sum >/dev/null; then
		sha256=(sha256sum -c)
	else
		sha256=(shasum -a 256 -c)
	fi
	for t in $GNU_TARBALLS; do
		(cd "$SRC/gnu" && echo "$(gnu_sha256 "$t")  $t.tar.xz" | "${sha256[@]}") || {
			echo "error: $SRC/gnu/$t.tar.xz does not match its SHA-256 hash. Delete it and run the fetch step again." >&2
			exit 1
		}
	done
}

# pspsdk needs autoconf and automake, and the m4 of macOS is too old for autoconf.
step_host() {
	command -v autoreconf >/dev/null && return
	log "host autotools"
	rm -rf "$B/host" && mkdir -p "$B/host"
	verify_gnu
	for t in $GNU_TARBALLS; do
		tar -xf "$SRC/gnu/$t.tar.xz" -C "$B/host"
		(cd "$B/host/$t" && ./configure -q --prefix="$O32/host" && make -s -j"$JOBS" && make -s install) >"$B/host/$t.log" 2>&1
	done
}

# LLVM's MIPS backend can fold 64-bit shifts by a variable amount to zero (see ExpandI64Shifts.cpp). The plugin that
# expands them only needs clang and llvm-config, so it comes first, and every wrapper loads it. The SDK script copies
# it into the SDK for the managed code.
step_plugin() {
	log "ExpandI64Shifts plugin"
	local cxxflags plugin_link
	mkdir -p "$O32/lib"
	if [[ "$(uname)" == Darwin ]]; then
		# The plugin takes LLVM's symbols from clang when it is loaded.
		plugin_link=-Wl,-undefined,dynamic_lookup
	else
		plugin_link=-shared
	fi
	cxxflags="$("$llvm_bin/llvm-config" --cxxflags)"
	[[ "$("$llvm_bin/llvm-config" --has-rtti)" == YES ]] || cxxflags+=" -fno-rtti"
	# shellcheck disable=SC2086 # cxxflags holds several flags.
	"$llvm_bin/clang++" -shared -fPIC -O2 -DNDEBUG $cxxflags "$plugin_link" "$here/../ExpandI64Shifts.cpp" -o "$PLUGIN"
}

step_wrappers() {
	log "compiler wrappers"
	mkdir -p "$O32/bin" "$O32/libexec" "$SYS/include"
	for t in clang clang++; do
		cat >"$O32/bin/psp-o32-$t" <<-EOF
		#!/bin/sh
		# $t for the PSP with LLVM's o32 single-float ABI and the o32 sysroot, and the pass plugin that expands
		# 64-bit shifts. Assembly goes through psp-as (libexec/as), so Allegrex and VFPU instructions work.
		O32="\$(cd "\$(dirname "\$0")/.." && pwd)"
		exec "$llvm_bin/$t" --target=mipsel-unknown-elf -mcpu=mips2 -mabi=32 -msingle-float -mhard-float -mfp32 \\
		  -mno-abicalls -fno-pic -G0 -mno-check-zero-division -femulated-tls -fno-integrated-as -B"\$O32/libexec" \\
		  -fpass-plugin="\$O32/lib/$(basename "$PLUGIN")" -Wno-unused-command-line-argument \\
		  -include "\$O32/psp/include/psp-o32-clang.h" -nostdlibinc -idirafter "\$O32/psp/include" "\$@"
		EOF
	done
	cat >"$O32/libexec/as" <<-EOF
	#!/bin/sh
	# clang passes -march mips2; psp-as needs allegrex to accept Allegrex and VFPU instructions.
	for a in "\$@"; do
	  shift
	  case "\$prev" in -march) a=allegrex ;; esac
	  prev="\$a"
	  set -- "\$@" "\$a"
	done
	exec "$PSPDEV/bin/psp-as" "\$@"
	EOF
	cat >"$O32/bin/psp-o32-link" <<-EOF
	#!/bin/sh
	# Link driver: psp-gcc only links here, with the o32 startup files and libraries.
	# It never compiles, because gcc's o32 passes float arguments differently from clang.
	for a in "\$@"; do
	  case "\$a" in -c|-S|-E|*.c|*.cc|*.cpp|*.S|*.s) echo "psp-o32-link: links objects only (got \$a)" >&2; exit 2 ;; esac
	done
	O32="\$(cd "\$(dirname "\$0")/.." && pwd)"
	exec "$PSPDEV/bin/psp-gcc" -mabi=32 -specs="\$O32/psp/lib/o32.specs" "\$@"
	EOF
	chmod +x "$O32/bin/"psp-o32-* "$O32/libexec/as"
	# psp-gcc's predefined macros and Allegrex builtins, for clang. Headers and sources select PSP and Allegrex
	# paths with these (newlib's _POSIX_TIMERS, strlen, memcpy and memset; pspsdk's htonl and FPU helpers). The
	# header itself has no comments because it is force-included and `clang -E -C` output (NativeAOT's
	# AsmOffsets.cs) keeps them.
	cat >"$SYS/include/psp-o32-clang.h" <<-'EOF'
	#ifndef PSP_O32_CLANG_H
	#define PSP_O32_CLANG_H
	#define PSP 1
	#define _PSP 1
	#define __PSP__ 1
	#define __psp__ 1
	#undef __mips
	#define __mips 2
	#undef _MIPS_ISA
	#define _MIPS_ISA _MIPS_ISA_MIPS2
	#undef _MIPS_ARCH
	#define _MIPS_ARCH "allegrex"
	#define _MIPS_ARCH_ALLEGREX 1
	#define _MIPS_TUNE "allegrex"
	#define _MIPS_TUNE_ALLEGREX 1
	#define _R3000 1
	#define __R3000 1
	#define __R3000__ 1
	#define __mips_strict_alignment 1
	#define __builtin_allegrex_wsbh(x) ((((unsigned int)(x) & 0x00ff00ffu) << 8) | (((unsigned int)(x) >> 8) & 0x00ff00ffu))
	#define __builtin_allegrex_wsbw(x) __builtin_bswap32((unsigned int)(x))
	#define __builtin_allegrex_sqrt_s(x) __builtin_sqrtf(x)
	#define __builtin_allegrex_ceil_w_s(x) ((int)__builtin_ceilf(x))
	#define __builtin_allegrex_floor_w_s(x) ((int)__builtin_floorf(x))
	#define __builtin_allegrex_trunc_w_s(x) ((int)(x))
	#define __builtin_allegrex_round_w_s(x) ((int)__builtin_rintf(x))
	#endif
	EOF
}

# The libraries of the sysroot and everything that is built with the wrappers need the plugin. Without it, LLVM keeps
# the 64-bit shifts by a variable amount in the IR, where its MIPS backend can miscompile them, and a missing, stale
# or unloadable plugin would go unnoticed. The test source has such shifts, so the wrappers must leave none of them
# in its IR. The plain compile checks that the test sees them at all.
step_selftest() {
	log "ExpandI64Shifts self-test"
	local src="$here/selftest/shifts.c" out="$B/selftest" shift_pattern='= (shl|lshr|ashr)( nuw| nsw| exact)* i64 [^,]+, %'
	rm -rf "$out" && mkdir -p "$out"
	"$CLANG" --target=mipsel-unknown-elf -mcpu=mips2 -mabi=32 -O2 -S -emit-llvm -nostdlibinc "$src" -o "$out/plain.ll"
	"$CC32" -O2 -S -emit-llvm "$src" -o "$out/expanded.ll"
	if ! grep -Eq "$shift_pattern" "$out/plain.ll"; then
		echo "error: the self-test source has no 64-bit shift by a variable amount: $out/plain.ll" >&2
		exit 1
	fi
	if grep -E "$shift_pattern" "$out/expanded.ll"; then
		echo "error: psp-o32-clang left 64-bit shifts by a variable amount: is $PLUGIN loaded? See $out/expanded.ll" >&2
		exit 1
	fi
}

step_newlib() {
	log "newlib"
	rm -rf "$B/newlib" && mkdir -p "$B/newlib"
	(
		cd "$B/newlib"
		"$SRC/newlib/configure" --prefix="$O32" --target=psp \
			CC_FOR_TARGET="$CC32" AR_FOR_TARGET=psp-ar RANLIB_FOR_TARGET=psp-ranlib \
			AS_FOR_TARGET=psp-as LD_FOR_TARGET=psp-ld NM_FOR_TARGET=psp-nm \
			--enable-newlib-retargetable-locking --enable-newlib-multithread \
			--enable-newlib-io-c99-formats --enable-newlib-iconv \
			--enable-newlib-iconv-encodings=us_ascii,utf8,utf16,utf_16be,utf_16le,ucs_2,ucs_2be,ucs_2le,ucs_2_internal,ucs_4_internal,iso_8859_1
		make -j"$JOBS" all
		make install
	) >"$B/newlib.log" 2>&1
}

step_pthread() {
	log "pthread-embedded"
	rm -rf "$B/pthread-embedded"
	cp -R "$SRC/pthread-embedded" "$B/pthread-embedded"
	# pspdev's flags without -flto and -Werror (clang warns where gcc does not).
	(
		cd "$B/pthread-embedded/platform/psp"
		make -j"$JOBS" CC="$CC32" CFLAGS="-mno-gpopt -Wall -O3 -I. -I../.. -I../helper"
		make install DESTDIR="$SYS" CC="$CC32"
	) >"$B/pthread.log" 2>&1
}

step_pspsdk() {
	log "pspsdk"
	rm -rf "$B/pspsdk"
	cp -R "$SRC/pspsdk" "$B/pspsdk"
	# gcc accepts float operands for "r" (the GPR holds the float's bits); clang needs the bit cast.
	perl -pi -e 's/"r"\(([a-z]+)\)/"r"(__builtin_bit_cast(unsigned int, $1))/g' "$B/pspsdk/src/gum/pspgum_vfpu.c"
	# psp-prxgen copies only PROGBITS sections into the module image. clang puts constructors in .init_array
	# (psp-gcc uses .ctors), which would then load as zeros and call the module base. ld keeps the INIT_ARRAY
	# type whatever the linker script says, so build a psp-prxgen that also copies the arrays.
	perl -pi -e 's/^(#include "prxtypes.h")$/$1\n#define HAS_DATA(t) ((t) == SHT_PROGBITS || (t) == 14 || (t) == 15 || (t) == 16)/;
		s/g_elfsections\[i\]\.iType == SHT_PROGBITS/HAS_DATA(g_elfsections[i].iType)/g' "$B/pspsdk/tools/psp-prxgen.c"
	(
		cd "$B/pspsdk"
		./bootstrap
		PSP_CC="$CC32" PSP_CXX="$CXX32" ./configure --with-pspdev="$O32"
		# configure's flags without -Werror (clang warns where gcc does not).
		local flags="-g -O2 -mno-gpopt -Wall -D_PSP_FW_VERSION=600"
		make -C src -j"$JOBS" CFLAGS="$flags" CXXFLAGS="$flags -fno-exceptions -fno-rtti"
		make -C src install
		make -C tools psp-prxgen
		install -m 755 tools/psp-prxgen "$O32/bin/psp-prxgen"
	) >"$B/pspsdk.log" 2>&1
	# psp-gcc's default libraries live in psp/lib (see pspsdk's build-and-install.sh).
	for l in cglue pthreadglue pspprof psputility psprtc pspnet_inet pspnet_resolver pspsdk pspmodinfo pspuser pspkernel; do
		ln -sf "../sdk/lib/lib$l.a" "$SYS/lib/lib$l.a"
	done
}

step_shims() {
	log "import stub shims"
	rm -rf "$B/shims"
	python3 -I "$here/gen-stub-shims.py" --sdk "$SYS/sdk" \
		--sysinclude "$("$CLANG" -print-resource-dir)/include" --sysinclude "$SYS/include" \
		--clang "$CLANG" --cc "$CC32" --cxx "$CXX32" --binutils "$PSPDEV/bin/psp-" --work "$B/shims" --report "$O32/shims.txt"
}

step_crt() {
	log "crt files"
	for f in crti crtn; do "$CC32" -c "$here/crt/$f.S" -o "$SYS/lib/$f.o"; done
	"$CC32" -O2 -c "$here/crt/crtbegin.c" -o "$SYS/lib/crtbegin.o"
}

step_builtins() {
	log "compiler-rt builtins"
	local dir="$SRC/llvm-project/compiler-rt/lib/builtins" out="$B/builtins" srcs
	rm -rf "$out" && mkdir -p "$out"
	srcs=$(awk '/^set\(GENERIC_SOURCES/,/^\)/' "$dir/CMakeLists.txt" | grep -o '[a-z0-9_]*\.c' |
		grep -vE 'apple_versioning|os_version_check|trampoline_setup')
	for s in $srcs emutls.c; do
		"$CC32" -O2 -fno-builtin -ffunction-sections -fdata-sections -c "$dir/$s" -o "$out/${s%.c}.o"
	done
	rm -f "$SYS/lib/libcompiler_rt.a"
	psp-ar rcs "$SYS/lib/libcompiler_rt.a" "$out"/*.o
}

step_atomic() {
	log "libatomic"
	mkdir -p "$B/atomic"
	"$CC32" -O2 -Wall -Werror -ffunction-sections -I"$here/../../../../src/native/minipal/embedded" -c "$here/atomic/atomic.c" -o "$B/atomic/atomic.o"
	rm -f "$SYS/lib/libatomic.a"
	psp-ar rcs "$SYS/lib/libatomic.a" "$B/atomic/atomic.o"
}

step_support() {
	log "POSIX and C++ ABI gaps of pspdev's libraries (libpspo32)"
	rm -rf "$B/support" && mkdir -p "$B/support"
	for f in "$here"/support/*.c; do
		"$CC32" -O2 -Wall -Werror -I"$SYS/sdk/include" -c "$f" -o "$B/support/$(basename "${f%.c}").o"
	done
	for f in "$here"/support/*.cpp; do
		"$CXX32" -O2 -Wall -Werror -fno-exceptions -fno-rtti -c "$f" -o "$B/support/$(basename "${f%.cpp}").o"
	done
	rm -f "$SYS/lib/libpspo32.a"
	psp-ar rcs "$SYS/lib/libpspo32.a" "$B"/support/*.o
}

# psp-prxgen as the pspsdk step patches it, from the sources that the dist step saves. The pspsdk step installs its own.
step_prxgen() {
	log "psp-prxgen"
	local src
	src="$(dirname "$here")/prxgen"
	mkdir -p "$O32/bin"
	"$llvm_bin/clang" -O2 -w -I"$src" "$src/psp-prxgen.c" -o "$O32/bin/psp-prxgen"
}

# What another machine needs to use the libraries of this sysroot. Everything in it may be redistributed: pspsdk and
# newlib have BSD-style licenses, compiler-rt the Apache license with the LLVM exceptions, and pthread-embedded the
# LGPL, which is why its source comes along.
step_dist() {
	log "files to redistribute"
	local dist="$O32/dist"
	rm -rf "$dist" && mkdir -p "$dist/prxgen" "$dist/o32/selftest" "$dist/licenses" "$dist/sources"
	# Without links, which a package can't hold.
	cp -RL "$SYS" "$dist/psp"
	rm -rf "$dist/psp/sdk/samples"
	cp "$here/../build-o32-sysroot.sh" "$here/../ExpandI64Shifts.cpp" "$here/../ExpandI64Shifts.h" "$dist/"
	cp "$here/selftest/shifts.c" "$dist/o32/selftest/"
	cp "$B/pspsdk/tools/psp-prxgen.c" "$B/pspsdk/tools/types.h" "$B/pspsdk/tools/elftypes.h" "$B/pspsdk/tools/prxtypes.h" "$dist/prxgen/"
	printf '#define HAVE_STDINT_H 1\n#define HAVE_INTTYPES_H 1\n' > "$dist/prxgen/config.h"

	local f
	mkdir "$dist/licenses/pspsdk" "$dist/licenses/newlib" "$dist/licenses/pthread-embedded" "$dist/licenses/compiler-rt"
	cp "$SRC/pspsdk/LICENSE" "$dist/licenses/pspsdk/"
	for f in "$SRC"/newlib/COPYING*; do cp "$f" "$dist/licenses/newlib/"; done
	for f in "$SRC"/pthread-embedded/COPYING*; do cp "$f" "$dist/licenses/pthread-embedded/"; done
	cp "$SRC/llvm-project/compiler-rt/LICENSE.TXT" "$dist/licenses/compiler-rt/"
	tar -C "$SRC" --exclude=.git -czf "$dist/sources/pthread-embedded-$PTHREAD_REV.tar.gz" pthread-embedded
	cat > "$dist/README.md" <<-EOF
	# Libraries of the PSP for clang

	Built by eng/embedded/psp/build-o32-sysroot.sh of https://github.com/GerardSmit/runtimelab from
	pspsdk \`$PSPSDK_REV\`, newlib \`$NEWLIB_REV\` and pthread-embedded \`$PTHREAD_REV\` of https://github.com/pspdev,
	and compiler-rt of LLVM \`$LLVM_TAG\`. Their licenses are in licenses/.

	pthread-embedded is under the GNU Lesser General Public License, version 2.1 or later, and is linked into every app
	(psp/lib/libpthread.a). Its source is in sources/; the script above builds it. If you pass on an app, the license
	asks you to give its users what they need to link it with a changed version of that library.
	EOF
}

# gcc searches its own EABI crt files and pspdev's psp/lib before any sysroot, so the specs name every startup
# file and library directory explicitly. o32-prx.specs goes after o32.specs and only swaps crt0.o for crt0_prx.o.
step_specs() {
	log "specs"
	local L="$SYS/lib"
	cat >"$L/o32.specs" <<-EOF
	*startfile:
	$L/crt0.o $L/crti.o $L/crtbegin.o

	*endfile:
	$L/crtn.o

	*libgcc:
	-lcompiler_rt -latomic -lpspo32

	*link:
	+ -L$L -L$SYS/sdk/lib

	EOF
	cat >"$L/o32-prx.specs" <<-EOF
	*startfile:
	$L/crt0_prx.o $L/crti.o $L/crtbegin.o

	EOF
}

shift
steps=("$@")
[ ${#steps[@]} -eq 0 ] && steps=(fetch host plugin wrappers selftest newlib pthread pspsdk shims crt builtins atomic support specs dist)
mkdir -p "$B"
for s in "${steps[@]}"; do "step_$s"; done
log done
