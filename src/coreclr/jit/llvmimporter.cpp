// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The parts of the importer that only the LLVM backend needs.

#include "jitpch.h"
#ifdef _MSC_VER
#pragma hdrstop
#endif

//------------------------------------------------------------------------
// impIsPackedField: Can a field of a "Pack=1" struct be at a misaligned address?
//
// Arguments:
//    field - The accessed instance field
//    obj   - The object or address the field is of
//    type  - The type of the access
//
// Return Value:
//    Whether the field, or a field around it, is in a struct that does not have the alignment of "type", reached
//    through a byref or a variable index. Objects and locals are aligned, so for their fields the offset says enough.
//
// Notes:
//    LLVM assumes accesses are naturally aligned, and only the importer still knows the struct.
//
bool Compiler::impIsPackedField(CORINFO_FIELD_HANDLE field, GenTree* obj, var_types type)
{
    if ((type == TYP_STRUCT) || varTypeIsGC(type))
    {
        return false;
    }

    unsigned alignment = min(genTypeSize(type), static_cast<unsigned>(TARGET_POINTER_SIZE));
    bool isPacked = false;
    while (true)
    {
        CORINFO_CLASS_HANDLE owner = info.compCompHnd->getFieldClass(field);
        isPacked |= eeIsValueClass(owner) && (info.compCompHnd->getClassAlignmentRequirement(owner) < alignment);

        if (!obj->OperIs(GT_FIELD_ADDR) || !obj->AsFieldAddr()->IsInstance())
        {
            break;
        }
        field = obj->AsFieldAddr()->gtFldHnd;
        obj = obj->AsFieldAddr()->GetFldObj();
    }

    return isPacked && !obj->TypeIs(TYP_REF) && !obj->OperIs(GT_LCL_ADDR);
}

//------------------------------------------------------------------------
// impMarkPackedFieldIndir: Mark an indirection of the address of a field
// as unaligned if "impIsPackedField" says so
//
// Arguments:
//    indir - The indirection
//
void Compiler::impMarkPackedFieldIndir(GenTreeIndir* indir)
{
    GenTree* addr = indir->Addr();
    if (addr->OperIs(GT_FIELD_ADDR) && addr->AsFieldAddr()->IsInstance() &&
        impIsPackedField(addr->AsFieldAddr()->gtFldHnd, addr->AsFieldAddr()->GetFldObj(), indir->TypeGet()))
    {
        indir->gtFlags |= GTF_IND_UNALIGNED;
    }
}

//------------------------------------------------------------------------
// impSpillObjOfPackedField: Make the address of a packed field cheap and safe to clone
//
// Arguments:
//    addr - The address that a "dup" duplicates, as for "s.x += 1"
//
// Return Value:
//    Whether it is the address of a packed field, which should be cloned instead of stored to a temp: the indirections
//    must see the field.
//
bool Compiler::impSpillObjOfPackedField(GenTree* addr)
{
    if (!addr->OperIs(GT_FIELD_ADDR) || !addr->AsFieldAddr()->IsInstance())
    {
        return false;
    }

    GenTreeFieldAddr* fieldAddr = addr->AsFieldAddr();
    CORINFO_CLASS_HANDLE fieldClass;
    var_types fieldType = JITtype2varType(info.compCompHnd->getFieldType(fieldAddr->gtFldHnd, &fieldClass));
    if (!impIsPackedField(fieldAddr->gtFldHnd, fieldAddr->GetFldObj(), fieldType))
    {
        return false;
    }

    while (fieldAddr->GetFldObj()->OperIs(GT_FIELD_ADDR))
    {
        fieldAddr = fieldAddr->GetFldObj()->AsFieldAddr();
    }
    GenTree* obj = fieldAddr->GetFldObj();
    if (!obj->IsLocal())
    {
        const unsigned objNum = lvaGrabTemp(true DEBUGARG("dup spill of a packed field"));
        impStoreToTemp(objNum, obj, CHECK_SPILL_ALL);
        fieldAddr->gtOp1 = gtNewLclvNode(objNum, genActualType(obj->TypeGet()));
    }
    return true;
}
