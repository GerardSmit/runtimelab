/* compiler-rt's __clear_cache has no MIPS path outside Linux and BSD. Code that writes instructions calls it. */
#include <psputils.h>

void __clear_cache(void *begin, void *end)
{
	unsigned int size = (char *)end - (char *)begin;
	sceKernelDcacheWritebackRange(begin, size);
	sceKernelIcacheInvalidateRange(begin, size);
}
