// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "common.h"
#include "CommonTypes.h"
#include "CommonMacros.h"

// Managed filters and catch selection run before the physical unwind. The native
// exception carries no object references. Each landing pad consumes it before
// entering managed code, so a finally can itself throw or trigger a collection.
#ifdef HOST_WINDOWS
static constexpr DWORD ManagedExceptionCode = 0xe0444c4d;

EXTERN_C LONG RhpLlvmExceptionFilter(EXCEPTION_POINTERS* pointers, void*)
{
    return pointers->ExceptionRecord->ExceptionCode == ManagedExceptionCode
        ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH;
}

#ifdef _M_X64
// The nonvolatile registers of a frame. "Gpr" is indexed by the register numbers of the
// unwind codes. Must match amd64/NativeExceptionHandling.asm.
struct NativeContext
{
    DWORD64 Gpr[16];
    DWORD64 Rip;
    DWORD64 Padding;
    M128A Xmm[10]; // xmm6 - xmm15.
};

static constexpr int RegisterRsp = 4;

EXTERN_C void RhpLlvmCaptureNonvolatileContext(NativeContext* pContext);
EXTERN_C DECLSPEC_NORETURN void RhpLlvmRestoreNonvolatileContext(NativeContext* pContext, size_t shadowStackPopCount, DWORD64 rax);

// The layout of the language specific data of "__C_specific_handler".
struct CScopeTableEntry
{
    ULONG BeginAddress;
    ULONG EndAddress;
    ULONG HandlerAddress;
    ULONG JumpTarget;
};

struct CScopeTable
{
    ULONG Count;
    CScopeTableEntry Entries[1];
};

union UnwindCode
{
    struct
    {
        BYTE CodeOffset;
        BYTE UnwindOp : 4;
        BYTE OpInfo : 4;
    };
    USHORT FrameOffset;
};

struct UnwindInfo
{
    BYTE Version : 3;
    BYTE Flags : 5;
    BYTE SizeOfProlog;
    BYTE CountOfCodes;
    BYTE FrameRegister : 4;
    BYTE FrameOffset : 4;
    UnwindCode Codes[1];
};

enum UnwindOp
{
    UWOP_PUSH_NONVOL = 0,
    UWOP_ALLOC_LARGE = 1,
    UWOP_ALLOC_SMALL = 2,
    UWOP_SET_FPREG = 3,
    UWOP_SAVE_NONVOL = 4,
    UWOP_SAVE_NONVOL_FAR = 5,
    UWOP_EPILOG = 6, // Version 2 only.
    UWOP_SAVE_XMM128 = 8,
    UWOP_SAVE_XMM128_FAR = 9,
};

extern "C" IMAGE_DOS_HEADER __ImageBase;

// The function table of this image, which has the runtime and all managed code.
static RUNTIME_FUNCTION* s_pFunctionTable;
static DWORD s_functionCount;

static void InitializeFunctionTable()
{
    BYTE* pImageBase = reinterpret_cast<BYTE*>(&__ImageBase);
    IMAGE_NT_HEADERS* pNtHeaders = reinterpret_cast<IMAGE_NT_HEADERS*>(pImageBase + __ImageBase.e_lfanew);
    IMAGE_DATA_DIRECTORY* pDirectory = &pNtHeaders->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXCEPTION];
    s_functionCount = pDirectory->Size / sizeof(RUNTIME_FUNCTION);
    s_pFunctionTable = reinterpret_cast<RUNTIME_FUNCTION*>(pImageBase + pDirectory->VirtualAddress);
}

static RUNTIME_FUNCTION* LookupFunction(DWORD rva)
{
    // The table is sorted by address.
    DWORD low = 0;
    DWORD high = s_functionCount;
    while (low < high)
    {
        DWORD middle = low + (high - low) / 2;
        RUNTIME_FUNCTION* pFunction = &s_pFunctionTable[middle];
        if (rva < pFunction->BeginAddress)
        {
            high = middle;
        }
        else if (rva >= pFunction->EndAddress)
        {
            low = middle + 1;
        }
        else
        {
            return pFunction;
        }
    }

    return nullptr;
}

// Unwinds a frame stopped at a call in the body of its function, like "RtlVirtualUnwind" does. Returns the
// unwind info, or null for what this does not handle: chained unwind info, unknown unwind codes, or a
// position in a prolog.
static UnwindInfo* UnwindFrame(DWORD64 imageBase, RUNTIME_FUNCTION* pFunction, NativeContext* pContext)
{
    UnwindInfo* pInfo = reinterpret_cast<UnwindInfo*>(imageBase + pFunction->UnwindData);
    if (((pInfo->Version != 1) && (pInfo->Version != 2)) || ((pInfo->Flags & UNW_FLAG_CHAININFO) != 0) ||
        ((pContext->Rip - imageBase - pFunction->BeginAddress) < pInfo->SizeOfProlog))
    {
        return nullptr;
    }

    DWORD64 frame = pContext->Gpr[RegisterRsp];
    if (pInfo->FrameRegister != 0)
    {
        frame = pContext->Gpr[pInfo->FrameRegister] - pInfo->FrameOffset * 16;
    }

    UnwindCode* pCodes = pInfo->Codes;
    for (unsigned i = 0; i < pInfo->CountOfCodes; i++)
    {
        UnwindCode code = pCodes[i];
        switch (code.UnwindOp)
        {
            case UWOP_PUSH_NONVOL:
                pContext->Gpr[code.OpInfo] = *reinterpret_cast<DWORD64*>(pContext->Gpr[RegisterRsp]);
                pContext->Gpr[RegisterRsp] += 8;
                break;
            case UWOP_ALLOC_LARGE:
                if (code.OpInfo == 0)
                {
                    pContext->Gpr[RegisterRsp] += pCodes[i + 1].FrameOffset * 8;
                    i += 1;
                }
                else
                {
                    pContext->Gpr[RegisterRsp] += pCodes[i + 1].FrameOffset + (pCodes[i + 2].FrameOffset << 16);
                    i += 2;
                }
                break;
            case UWOP_ALLOC_SMALL:
                pContext->Gpr[RegisterRsp] += code.OpInfo * 8 + 8;
                break;
            case UWOP_SET_FPREG:
                pContext->Gpr[RegisterRsp] = frame;
                break;
            case UWOP_SAVE_NONVOL:
                pContext->Gpr[code.OpInfo] = *reinterpret_cast<DWORD64*>(frame + pCodes[i + 1].FrameOffset * 8);
                i += 1;
                break;
            case UWOP_SAVE_NONVOL_FAR:
                pContext->Gpr[code.OpInfo] = *reinterpret_cast<DWORD64*>(
                    frame + pCodes[i + 1].FrameOffset + (pCodes[i + 2].FrameOffset << 16));
                i += 2;
                break;
            case UWOP_SAVE_XMM128:
                if (code.OpInfo < 6)
                {
                    return nullptr;
                }
                pContext->Xmm[code.OpInfo - 6] = *reinterpret_cast<M128A*>(frame + pCodes[i + 1].FrameOffset * 16);
                i += 1;
                break;
            case UWOP_SAVE_XMM128_FAR:
                if (code.OpInfo < 6)
                {
                    return nullptr;
                }
                pContext->Xmm[code.OpInfo - 6] = *reinterpret_cast<M128A*>(
                    frame + pCodes[i + 1].FrameOffset + (pCodes[i + 2].FrameOffset << 16));
                i += 2;
                break;
            case UWOP_EPILOG:
                if (pInfo->Version != 2)
                {
                    return nullptr;
                }
                break;
            default:
                return nullptr;
        }
    }

    DWORD64 rsp = pContext->Gpr[RegisterRsp];
    pContext->Rip = *reinterpret_cast<DWORD64*>(rsp);
    pContext->Gpr[RegisterRsp] = rsp + 8;
    return pInfo;
}

// Unwinds the native stack to the nearest managed landing pad without raising an
// OS exception. The managed first pass has already chosen the handler, and every
// managed landing pad is an SEH "__except" whose filter, "RhpLlvmExceptionFilter",
// accepts the managed exception. So the result of the OS dispatch is known in
// advance: unwind to the first frame with an active scope of that filter. Doing
// it here saves the kernel transitions of "RaiseException" and "NtContinue" and
// the two OS walks of the stack, which take most of the time of a throw.
//
// Returns only if a frame on the way would need the OS: a scope with another
// filter or a termination handler, another language handler (C++ code), a frame
// outside this image or with unwind info this does not handle, or the end of the
// stack. The caller then raises the exception as before, which gives the same
// result, just slower.
static __declspec(noinline) void UnwindToManagedLandingPad()
{
    if (s_pFunctionTable == nullptr)
    {
        InitializeFunctionTable();
    }

    DWORD64 imageBase = reinterpret_cast<DWORD64>(&__ImageBase);
    DWORD64 imageEnd = imageBase + reinterpret_cast<IMAGE_NT_HEADERS*>(imageBase + __ImageBase.e_lfanew)->OptionalHeader.SizeOfImage;

    NativeContext context;
    NativeContext frameContext;
    RhpLlvmCaptureNonvolatileContext(&context);

    // The return addresses skipped so far, which the CET shadow stack still holds.
    size_t unwoundFrameCount = 0;
    bool isFirstFrame = true;
    while (true)
    {
        if ((context.Rip < imageBase) || (context.Rip >= imageEnd))
        {
            return;
        }

        RUNTIME_FUNCTION* pFunction = LookupFunction(static_cast<DWORD>(context.Rip - imageBase));
        if (pFunction == nullptr)
        {
            // Managed code and the runtime have no leaf functions between the throw and its handler.
            return;
        }

        frameContext = context;
        UnwindInfo* pInfo = UnwindFrame(imageBase, pFunction, &context);
        if (pInfo == nullptr)
        {
            return;
        }

        // This frame's handler is a "/GS" cookie check, because of its buffers.
        if (!isFirstFrame && ((pInfo->Flags & (UNW_FLAG_EHANDLER | UNW_FLAG_UHANDLER)) != 0))
        {
            ULONG* pHandlerRva = reinterpret_cast<ULONG*>(&pInfo->Codes[(pInfo->CountOfCodes + 1) & ~1]);
            if ((imageBase + *pHandlerRva) != reinterpret_cast<DWORD64>(&__C_specific_handler))
            {
                return;
            }

            // Find the scope "__C_specific_handler" would pick, the same way it does.
            DWORD64 controlRva = frameContext.Rip - imageBase;
            CScopeTable* pScopeTable = reinterpret_cast<CScopeTable*>(pHandlerRva + 1);
            for (ULONG i = 0; i < pScopeTable->Count; i++)
            {
                CScopeTableEntry* pEntry = &pScopeTable->Entries[i];
                if ((controlRva < pEntry->BeginAddress) || (controlRva >= pEntry->EndAddress))
                {
                    continue;
                }

                if ((pEntry->JumpTarget == 0) ||
                    ((imageBase + pEntry->HandlerAddress) != reinterpret_cast<DWORD64>(&RhpLlvmExceptionFilter)))
                {
                    return;
                }

                // Resume like "RtlUnwindEx" would: in the frame's context, at the "__except" target, with the
                // exception code as the return value. The shadow stack also drops the return address of the
                // call below.
                frameContext.Rip = imageBase + pEntry->JumpTarget;
                RhpLlvmRestoreNonvolatileContext(&frameContext, unwoundFrameCount + 1, ManagedExceptionCode);
            }
        }

        isFirstFrame = false;
        unwoundFrameCount++;
    }
}
#endif // _M_X64
#else
// The Itanium landing pad matches the typeinfo for this type, not a catch-all.
struct LlvmManagedException {};
extern "C" void* __cxa_begin_catch(void*) noexcept;
extern "C" void __cxa_end_catch();

EXTERN_C void RhpLlvmEndCatch(void* exception)
{
    // An unwind that did not go through the C++ runtime has no native exception.
    if (exception == nullptr)
    {
        return;
    }

    __cxa_begin_catch(exception);
    __cxa_end_catch();
}

#if defined(HOST_OSX) && defined(HOST_ARM64)
#include <mach-o/compact_unwind_encoding.h>
#include <mach-o/getsect.h>
#include "volatile.h"

// Only the headers of libunwind are used. With assertions enabled, they log through functions of its source files,
// which are not part of this library.
#ifndef NDEBUG
#define NDEBUG
#endif
#include <external/llvm-libunwind/src/AddressSpace.hpp>
#include <external/llvm-libunwind/src/DwarfParser.hpp>

namespace
{
    // The templates instantiated with this type have internal linkage, so the linker cannot merge them with those of
    // another version of libunwind in the app.
    struct ImageAddressSpace : libunwind::LocalAddressSpace {};
}

using CfiParser = libunwind::CFI_Parser<ImageAddressSpace>;

// The nonvolatile registers of a frame. Must match arm64/NativeExceptionHandling.S.
struct NativeContext
{
    uint64_t Gpr[13]; // x19 - x28, fp, lr and sp, in the order of their DWARF numbers.
    uint64_t Pc;
    uint64_t Fpr[8]; // d8 - d15.
};

static constexpr int RegisterFp = UNW_AARCH64_FP - UNW_AARCH64_X19;
static constexpr int RegisterLr = UNW_AARCH64_LR - UNW_AARCH64_X19;
static constexpr int RegisterSp = UNW_AARCH64_SP - UNW_AARCH64_X19;

EXTERN_C void RhpLlvmCaptureNonvolatileContext(NativeContext* pContext);
EXTERN_C [[noreturn]] void RhpLlvmRestoreNonvolatileContext(NativeContext* pContext, uint64_t selector);

extern "C" const mach_header_64 __dso_handle __attribute__((visibility("hidden")));
extern "C" int __gxx_personality_v0(...);
extern "C" const uint8_t _ZTI20LlvmManagedException; // The typeinfo in the clause of a managed landing pad.

// The unwind sections of this image, which has the runtime and all managed code.
static const uint8_t* s_pUnwindInfo;
static uintptr_t s_ehFrame;
static size_t s_ehFrameSize;

static void InitializeUnwindSections()
{
    unsigned long size = 0;
    s_ehFrame = reinterpret_cast<uintptr_t>(getsectiondata(&__dso_handle, "__TEXT", "__eh_frame", &size));
    s_ehFrameSize = (s_ehFrame != 0) ? size : 0;

    // Store this last, as it tells other threads that the rest is there. Threads that get here at the same time
    // store the same values.
    const uint8_t* pUnwindInfo = getsectiondata(&__dso_handle, "__TEXT", "__unwind_info", &size);
    VolatileStore(&s_pUnwindInfo, pUnwindInfo);
}

struct FunctionInfo
{
    uint32_t Encoding; // The compact unwind encoding: that of a frame, or one that refers to the DWARF info below.
    uintptr_t StartAddress;
    uintptr_t Personality;
    uintptr_t LanguageSpecificData;
    CfiParser::FDE_Info Fde;
    CfiParser::CIE_Info Cie;
};

// Returns the index of the last entry that starts at or before the offset. The entries are sorted, and the first one
// must start at or before the offset.
template <typename TGetStart>
static uint32_t FindEntry(uint32_t count, uint32_t offset, TGetStart getStart)
{
    uint32_t low = 0;
    uint32_t high = count;
    while ((high - low) > 1)
    {
        uint32_t middle = low + (high - low) / 2;
        if (getStart(middle) <= offset)
        {
            low = middle;
        }
        else
        {
            high = middle;
        }
    }

    return low;
}

// Finds the function with the given address, like "UnwindCursor::getInfoFromCompactEncodingSection" of libunwind does.
// That class is not used, as its virtual methods refer to the private API "_dyld_find_unwind_sections".
//
// Returns false for what this does not handle: an address outside the code of this image, a function without unwind
// info, or a signal frame.
static bool LookupFunction(const uint8_t* pUnwindInfo, uintptr_t address, FunctionInfo* pFunction)
{
    auto* pHeader = reinterpret_cast<const unwind_info_section_header*>(pUnwindInfo);
    if ((pHeader->version != UNWIND_SECTION_VERSION) || (pHeader->indexCount < 2))
    {
        return false;
    }

    // The last page has no functions. It marks the end of the code.
    auto* pPages = reinterpret_cast<const unwind_info_section_header_index_entry*>(pUnwindInfo + pHeader->indexSectionOffset);
    uint32_t pageCount = pHeader->indexCount - 1;
    uintptr_t imageBase = reinterpret_cast<uintptr_t>(&__dso_handle);
    uintptr_t imageOffset = address - imageBase;
    if ((imageOffset < pPages[0].functionOffset) || (imageOffset >= pPages[pageCount].functionOffset))
    {
        return false;
    }

    uint32_t offset = static_cast<uint32_t>(imageOffset);
    auto* pPage = &pPages[FindEntry(pageCount, offset, [=](uint32_t i) { return pPages[i].functionOffset; })];
    const uint8_t* pPageData = pUnwindInfo + pPage->secondLevelPagesSectionOffset;
    uint32_t pageKind = *reinterpret_cast<const uint32_t*>(pPageData);
    uint32_t startOffset;
    uint32_t encoding;
    if (pageKind == UNWIND_SECOND_LEVEL_COMPRESSED)
    {
        auto* pPageHeader = reinterpret_cast<const unwind_info_compressed_second_level_page_header*>(pPageData);
        auto* pEntries = reinterpret_cast<const uint32_t*>(pPageData + pPageHeader->entryPageOffset);
        uint32_t entry = pEntries[FindEntry(pPageHeader->entryCount, offset - pPage->functionOffset,
            [=](uint32_t i) { return UNWIND_INFO_COMPRESSED_ENTRY_FUNC_OFFSET(pEntries[i]); })];
        startOffset = pPage->functionOffset + UNWIND_INFO_COMPRESSED_ENTRY_FUNC_OFFSET(entry);

        // The most common encodings are in a table for the whole image, the others in a table of the page.
        uint32_t encodingIndex = UNWIND_INFO_COMPRESSED_ENTRY_ENCODING_INDEX(entry);
        uint32_t commonCount = pHeader->commonEncodingsArrayCount;
        encoding = (encodingIndex < commonCount)
            ? reinterpret_cast<const uint32_t*>(pUnwindInfo + pHeader->commonEncodingsArraySectionOffset)[encodingIndex]
            : reinterpret_cast<const uint32_t*>(pPageData + pPageHeader->encodingsPageOffset)[encodingIndex - commonCount];
    }
    else if (pageKind == UNWIND_SECOND_LEVEL_REGULAR)
    {
        auto* pPageHeader = reinterpret_cast<const unwind_info_regular_second_level_page_header*>(pPageData);
        auto* pEntries = reinterpret_cast<const unwind_info_regular_second_level_entry*>(pPageData + pPageHeader->entryPageOffset);
        auto* pEntry = &pEntries[FindEntry(pPageHeader->entryCount, offset,
            [=](uint32_t i) { return pEntries[i].functionOffset; })];
        startOffset = pEntry->functionOffset;
        encoding = pEntry->encoding;
    }
    else
    {
        return false;
    }

    pFunction->Encoding = encoding;
    switch (encoding & UNWIND_ARM64_MODE_MASK)
    {
        case UNWIND_ARM64_MODE_FRAME:
        {
            pFunction->StartAddress = imageBase + startOffset;
            pFunction->Personality = 0;
            pFunction->LanguageSpecificData = 0;
            if ((encoding & UNWIND_HAS_LSDA) == 0)
            {
                return true;
            }

            auto* pEntries = reinterpret_cast<const unwind_info_section_header_lsda_index_entry*>(
                pUnwindInfo + pPage->lsdaIndexArraySectionOffset);
            uint32_t count = (pPage[1].lsdaIndexArraySectionOffset - pPage->lsdaIndexArraySectionOffset) / sizeof(*pEntries);
            auto* pEntry = &pEntries[FindEntry(count, startOffset, [=](uint32_t i) { return pEntries[i].functionOffset; })];
            uint32_t personalityIndex = (encoding & UNWIND_PERSONALITY_MASK) / (UNWIND_PERSONALITY_MASK & -UNWIND_PERSONALITY_MASK);
            if ((count == 0) || (pEntry->functionOffset != startOffset) ||
                (personalityIndex == 0) || (personalityIndex > pHeader->personalityArrayCount))
            {
                return false;
            }

            uint32_t personalityOffset =
                reinterpret_cast<const uint32_t*>(pUnwindInfo + pHeader->personalityArraySectionOffset)[personalityIndex - 1];
            pFunction->Personality = *reinterpret_cast<const uintptr_t*>(imageBase + personalityOffset);
            pFunction->LanguageSpecificData = imageBase + pEntry->lsdaOffset;
            return true;
        }

        case UNWIND_ARM64_MODE_DWARF:
        {
            // With this section size, "findFDE" only looks at the given entry. It would search the rest of the
            // section if the entry is not the right one.
            ImageAddressSpace addressSpace;
            uint32_t fdeOffset = encoding & UNWIND_ARM64_DWARF_SECTION_OFFSET;
            if ((fdeOffset >= s_ehFrameSize) ||
                !CfiParser::findFDE<libunwind::Registers_arm64>(addressSpace, address, s_ehFrame, fdeOffset + 1,
                    s_ehFrame + fdeOffset, &pFunction->Fde, &pFunction->Cie) ||
                pFunction->Cie.isSignalFrame)
            {
                return false;
            }

            pFunction->StartAddress = pFunction->Fde.pcStart;
            pFunction->Personality = pFunction->Cie.personality;
            pFunction->LanguageSpecificData = pFunction->Fde.lsda;
            return true;
        }

        default:
            // There is no unwind info, or that of a leaf function ("UNWIND_ARM64_MODE_FRAMELESS"), which has its
            // return address in lr. The functions here are at a call, which has overwritten lr.
            return false;
    }
}

// Returns where the context has the register with the given DWARF number, or null for a volatile register.
static uint64_t* GetRegister(NativeContext* pContext, uint32_t number)
{
    if ((number >= UNW_AARCH64_X19) && (number <= UNW_AARCH64_SP))
    {
        return &pContext->Gpr[number - UNW_AARCH64_X19];
    }
    if ((number >= UNW_AARCH64_V8) && (number <= UNW_AARCH64_V15))
    {
        return &pContext->Fpr[number - UNW_AARCH64_V8];
    }
    return nullptr;
}

// Unwinds the frame of a function that is at a call. The address is that of the call. Returns false for what this
// does not handle: a frame that saves volatile registers or signs its return address, one with DWARF expressions, or
// one that does not end above the stack pointer.
static bool UnwindFrame(const FunctionInfo& function, uintptr_t address, NativeContext* pContext)
{
    if ((function.Encoding & UNWIND_ARM64_MODE_MASK) == UNWIND_ARM64_MODE_FRAME)
    {
        // The frame pointer has the address of the saved fp and lr. The other saved registers are below them, in
        // pairs, of which the first register has the higher address.
        uint64_t* pFrame = reinterpret_cast<uint64_t*>(pContext->Gpr[RegisterFp]);
        uint64_t callerSp = reinterpret_cast<uint64_t>(pFrame + 2);
        if (callerSp <= pContext->Gpr[RegisterSp])
        {
            return false;
        }

        uint64_t* pSaved = pFrame;
        for (int i = 0; i < 5; i++)
        {
            if ((function.Encoding & (UNWIND_ARM64_FRAME_X19_X20_PAIR << i)) != 0)
            {
                pContext->Gpr[i * 2] = *--pSaved;
                pContext->Gpr[i * 2 + 1] = *--pSaved;
            }
        }
        for (int i = 0; i < 4; i++)
        {
            if ((function.Encoding & (UNWIND_ARM64_FRAME_D8_D9_PAIR << i)) != 0)
            {
                pContext->Fpr[i * 2] = *--pSaved;
                pContext->Fpr[i * 2 + 1] = *--pSaved;
            }
        }

        pContext->Gpr[RegisterFp] = pFrame[0];
        pContext->Gpr[RegisterSp] = callerSp;
        pContext->Pc = pFrame[1];
        return true;
    }

    ImageAddressSpace addressSpace;
    CfiParser::PrologInfo prolog;
    if (!CfiParser::parseFDEInstructions<libunwind::Registers_arm64>(addressSpace, function.Fde, function.Cie, address,
            libunwind::REGISTERS_ARM64, &prolog))
    {
        return false;
    }

    uint64_t* pCfaRegister = GetRegister(pContext, prolog.cfaRegister);
    if ((pCfaRegister == nullptr) ||
        (function.Cie.returnAddressRegister != UNW_AARCH64_LR) ||
        (prolog.savedRegisters[UNW_AARCH64_LR].location != CfiParser::kRegisterInCFA) ||
        (prolog.savedRegisters[UNW_AARCH64_RA_SIGN_STATE].value != 0))
    {
        return false;
    }

    // The canonical frame address is the stack pointer of the caller.
    uint64_t cfa = *pCfaRegister + prolog.cfaRegisterOffset;
    if (cfa <= pContext->Gpr[RegisterSp])
    {
        return false;
    }

    pContext->Gpr[RegisterSp] = cfa;
    for (uint32_t number = 0; number <= CfiParser::kMaxRegisterNumber; number++)
    {
        const CfiParser::RegisterLocation& saved = prolog.savedRegisters[number];
        if (saved.location == CfiParser::kRegisterUnused)
        {
            continue;
        }

        uint64_t* pRegister = GetRegister(pContext, number);
        if ((pRegister == nullptr) || (saved.location != CfiParser::kRegisterInCFA))
        {
            return false;
        }
        *pRegister = *reinterpret_cast<uint64_t*>(cfa + saved.value);
    }

    pContext->Pc = pContext->Gpr[RegisterLr];
    return true;
}

// Finds what "__gxx_personality_v0" would do for a call in the function, the same way it does. Returns false if that
// is anything other than continuing with the caller, for which the landing pad is null, or entering a managed landing
// pad: running a cleanup, catching another exception, checking an exception specification or terminating. The
// encodings are those that LLVM uses for macOS; it returns false for others too.
static bool FindManagedLandingPad(const FunctionInfo& function, uintptr_t address, uintptr_t* pLandingPad, uint64_t* pSelector)
{
    // The size of the data is not known in advance.
    constexpr uintptr_t NoEnd = UINTPTR_MAX;

    ImageAddressSpace addressSpace;
    uintptr_t current = function.LanguageSpecificData;
    uint8_t landingPadBaseEncoding = addressSpace.get8(current++);
    uint8_t typeEncoding = addressSpace.get8(current++);
    if (landingPadBaseEncoding != DW_EH_PE_omit)
    {
        return false;
    }

    uintptr_t typeTable = 0;
    if (typeEncoding != DW_EH_PE_omit)
    {
        uintptr_t typeTableOffset = addressSpace.getULEB128(current, NoEnd);
        typeTable = current + typeTableOffset;
    }

    uint8_t callSiteEncoding = addressSpace.get8(current++);
    if (callSiteEncoding != DW_EH_PE_uleb128)
    {
        return false;
    }

    uintptr_t callSiteTableSize = addressSpace.getULEB128(current, NoEnd);
    uintptr_t actionTable = current + callSiteTableSize;
    uintptr_t offset = address - function.StartAddress;
    while (current < actionTable)
    {
        uintptr_t start = addressSpace.getULEB128(current, actionTable);
        uintptr_t length = addressSpace.getULEB128(current, actionTable);
        uintptr_t landingPadOffset = addressSpace.getULEB128(current, actionTable);
        uintptr_t action = addressSpace.getULEB128(current, actionTable);
        if (offset < start)
        {
            // The entries are sorted, so none has the call.
            return false;
        }
        if ((offset - start) >= length)
        {
            continue;
        }

        if (landingPadOffset == 0)
        {
            *pLandingPad = 0;
            return true;
        }
        if (action == 0)
        {
            return false;
        }

        // The type index is zero for a cleanup and negative for an exception specification.
        uintptr_t actionRecord = actionTable + action - 1;
        int64_t typeIndex = addressSpace.getSLEB128(actionRecord, NoEnd);
        if ((typeIndex <= 0) || (typeEncoding != (DW_EH_PE_indirect | DW_EH_PE_pcrel | DW_EH_PE_sdata4)))
        {
            return false;
        }

        // The type table grows down. An entry is zero for a catch-all.
        uintptr_t typeEntry = typeTable - typeIndex * sizeof(int32_t);
        int32_t typeOffset = static_cast<int32_t>(addressSpace.get32(typeEntry));
        if ((typeOffset == 0) ||
            (addressSpace.getP(typeEntry + typeOffset) != reinterpret_cast<uintptr_t>(&_ZTI20LlvmManagedException)))
        {
            return false;
        }

        *pLandingPad = function.StartAddress + landingPadOffset;
        *pSelector = typeIndex;
        return true;
    }

    return false;
}

// Unwinds the native stack to the nearest managed landing pad without throwing a C++ exception. The managed first
// pass has already chosen the handler, and every managed landing pad catches "LlvmManagedException". So the result of
// the C++ throw is known in advance: unwind to the first frame with such a landing pad for its call. Doing it here
// saves one of the two walks of the stack, and asking dyld for the unwind sections of each frame. A finally needs a
// throw of its own to continue, so an exception can take many of them.
//
// Returns only if a frame on the way would need the C++ runtime: a landing pad for something else, another
// personality (Objective-C code), a frame outside this image or with unwind info this does not handle, or the end of
// the stack. The caller then throws the exception, which gives the same result, just slower.
static void UnwindToManagedLandingPad()
{
    const uint8_t* pUnwindInfo = VolatileLoad(&s_pUnwindInfo);
    if (pUnwindInfo == nullptr)
    {
        InitializeUnwindSections();
        pUnwindInfo = s_pUnwindInfo;
        if (pUnwindInfo == nullptr)
        {
            return;
        }
    }

    NativeContext context;
    FunctionInfo function;
    RhpLlvmCaptureNonvolatileContext(&context);
    while (true)
    {
        // The return address can belong to the next function or call site, if the call does not return.
        uintptr_t callAddress = context.Pc - 1;
        if (!LookupFunction(pUnwindInfo, callAddress, &function))
        {
            return;
        }

        if (function.LanguageSpecificData != 0)
        {
            uintptr_t landingPad;
            uint64_t selector;
            if ((function.Personality != reinterpret_cast<uintptr_t>(&__gxx_personality_v0)) ||
                !FindManagedLandingPad(function, callAddress, &landingPad, &selector))
            {
                return;
            }

            if (landingPad != 0)
            {
                context.Pc = landingPad;
                RhpLlvmRestoreNonvolatileContext(&context, selector);
            }
        }

        if (!UnwindFrame(function, callAddress, &context))
        {
            return;
        }
    }
}
#endif // HOST_OSX && HOST_ARM64
#endif

EXTERN_C void RhpLlvmResumeException()
{
#ifdef HOST_WINDOWS
#ifdef _M_X64
    UnwindToManagedLandingPad();
#endif
    RaiseException(ManagedExceptionCode, EXCEPTION_NONCONTINUABLE, 0, nullptr);
#else
#if defined(HOST_OSX) && defined(HOST_ARM64)
    UnwindToManagedLandingPad();
#endif
    throw LlvmManagedException{};
#endif
}

FCIMPL0(void, RhpThrowNativeException)
{
    RhpLlvmResumeException();
}
FCIMPLEND

FCIMPL0(void, RhpReleaseNativeException)
{
    // The landing pad has already released the native exception.
}
FCIMPLEND
