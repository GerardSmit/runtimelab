/* pspdev's newlib and libcglue have no sysconf, which the runtime's minipal calls. */
#include <errno.h>
#include <unistd.h>

long sysconf(int name)
{
	switch (name) {
	case _SC_PAGESIZE:
		return 4096; /* no MMU; only used to round stack sizes */
	case _SC_NPROCESSORS_CONF:
	case _SC_NPROCESSORS_ONLN:
		return 1;
	default:
		errno = EINVAL;
		return -1;
	}
}
