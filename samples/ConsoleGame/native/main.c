// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Starts the game: the C side of every console. The drawing is in the file of the console.

#include <stdint.h>
#include <stdlib.h>
#if defined(WUT)
#include <coreinit/thread.h>
#elif defined(SONY_PSP)
#include <pspkernel.h>
#elif defined(SONY_VITA)
#include <psp2/kernel/processmgr.h>
#endif

// Runs Main of the C# code and returns its exit code.
extern int nativeaot_main(int argc, char **argv);

// ConsoleMemorySize of the project: the memory for the GC and the runtime.
#if defined(NATIVEAOT_MEMORY_SIZE)
uint32_t _nativeaot_memory_size = NATIVEAOT_MEMORY_SIZE;
#endif

static char name[] = "game";
static char *arguments[] = { name, NULL };

// The end of the game. The runtime also calls it for Environment.Exit and an unhandled exception.
void SystemNative_Exit(int32_t code)
{
#if defined(SONY_PSP)
    sceKernelExitGame();
#elif defined(SONY_VITA)
    sceKernelExitProcess(code);
#endif
    exit(code);
}

#if defined(WUT)
// C# code has to run on CPU 1 of the Wii U, so the game gets a thread that stays there.
static OSThread game_thread;
static unsigned char game_stack[NATIVEAOT_STACK_SIZE] __attribute__((aligned(32)));

static int run_game(int argc, void *argv)
{
    return nativeaot_main(argc, argv);
}
#endif

int main(void)
{
    int code = -1;
#if defined(WUT)
    if (OSCreateThread(&game_thread, run_game, 1, (void *)arguments, game_stack + sizeof(game_stack), sizeof(game_stack),
            16, OS_THREAD_ATTRIB_AFFINITY_CPU1))
    {
        OSResumeThread(&game_thread);
        OSJoinThread(&game_thread, &code);
    }
#else
    code = nativeaot_main(1, arguments);
#endif
    SystemNative_Exit(code);
    return code;
}
