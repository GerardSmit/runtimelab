/* Runs the constructors and destructors of .init_array and .fini_array, where clang puts them.
   pspsdk's crt0 only calls _init and _fini. */
typedef void (*fn)(void);

/* A static image has no DSO; __cxa_atexit and __cxa_thread_atexit take this as its handle. */
void *__dso_handle __attribute__((visibility("hidden"))) = 0;

/* PROVIDEd by the PSP linker script. */
extern fn __preinit_array_start[], __preinit_array_end[];
extern fn __init_array_start[], __init_array_end[];
extern fn __fini_array_start[], __fini_array_end[];

static void __attribute__((used)) do_init(void)
{
	for (fn *f = __preinit_array_start; f < __preinit_array_end; f++)
		(*f)();
	for (fn *f = __init_array_start; f < __init_array_end; f++)
		(*f)();
}

static void __attribute__((used)) do_fini(void)
{
	for (fn *f = __fini_array_end; f > __fini_array_start;)
		(*--f)();
}

__asm__(".pushsection .init,\"ax\",@progbits\n\t.set push\n\t.set noreorder\n\tjal do_init\n\tnop\n\t.set pop\n\t.popsection");
__asm__(".pushsection .fini,\"ax\",@progbits\n\t.set push\n\t.set noreorder\n\tjal do_fini\n\tnop\n\t.set pop\n\t.popsection");
