# Generates src/Ops.g.cs: the opcodes with a regular shape, and the cases of the loop that run them.
# Each instruction is an array of ints: the opcode, then the operands. An operand is the offset of a value in the frame,
# unless it says "imm" or "target". The result comes first.
ops=[]; cases=[]
def op(name,n,body,loop=None):
    ops.append((name,n)); cases.append(f"                    case Op.{name}: {body} ip += {n+1}; continue;")
def br(name,n,cond):
    ops.append((name,n)); cases.append(f"                    case Op.{name}: if ({cond}) ip = code + ip[{n}]; else ip += {n+1}; continue;")
T={'I4':'int','I8':'long','R4':'float','R8':'double'}
U={'I4':'uint','I8':'ulong'}
def s(t,i): return f"*({t}*)(fp + ip[{i}])"
op('Mov4',2,f"{s('int',1)} = {s('int',2)};")
op('Mov8',2,f"{s('long',1)} = {s('long',2)};")
op('MovN',3,"Buffer.MemoryCopy(fp + ip[2], fp + ip[1], ip[3], ip[3]);")
for k,t in (('I1','sbyte'),('U1','byte'),('I2','short'),('U2','ushort')):
    op('LdFrame'+k,2,f"{s('int',1)} = {s(t,2)};")
op('StFrame1',2,f"{s('byte',1)} = {s('byte',2)};")
op('StFrame2',2,f"{s('short',1)} = {s('short',2)};")
op('Ldc4',2,f"{s('int',1)} = ip[2];")
op('Ldc8',3,f"{s('long',1)} = (uint)ip[2] | ((long)ip[3] << 32);")
for k,t in T.items():
    for n,o in (('Add','+'),('Sub','-'),('Mul','*'),('Div','/'),('Rem','%')):
        op(n+k,3,f"{s(t,1)} = {s(t,2)} {o} {s(t,3)};")
    op('Neg'+k,2,f"{s(t,1)} = -{s(t,2)};")
    for n,o in (('Ceq','=='),('Cgt','>'),('Clt','<')):
        op(n+k,3,f"{s('int',1)} = {s(t,2)} {o} {s(t,3)} ? 1 : 0;")
    if k[0]=='R':
        op('CgtUn'+k,3,f"{s('int',1)} = !({s(t,2)} <= {s(t,3)}) ? 1 : 0;")
        op('CltUn'+k,3,f"{s('int',1)} = !({s(t,2)} >= {s(t,3)}) ? 1 : 0;")
    else:
        u=U[k]
        for n,o in (('DivUn','/'),('RemUn','%')): op(n+k,3,f"{s(u,1)} = {s(u,2)} {o} {s(u,3)};")
        for n,o in (('And','&'),('Or','|'),('Xor','^')): op(n+k,3,f"{s(t,1)} = {s(t,2)} {o} {s(t,3)};")
        op('Shl'+k,3,f"{s(t,1)} = {s(t,2)} << {s('int',3)};")
        op('Shr'+k,3,f"{s(t,1)} = {s(t,2)} >> {s('int',3)};")
        op('ShrUn'+k,3,f"{s(u,1)} = {s(u,2)} >> {s('int',3)};")
        op('Not'+k,2,f"{s(t,1)} = ~{s(t,2)};")
        for n,o in (('AddOvf','+'),('SubOvf','-'),('MulOvf','*')):
            op(n+k,3,f"{s(t,1)} = checked({s(t,2)} {o} {s(t,3)});")
            op(n+'Un'+k,3,f"{s(u,1)} = checked({s(u,2)} {o} {s(u,3)});")
        op('CgtUn'+k,3,f"{s('int',1)} = {s(u,2)} > {s(u,3)} ? 1 : 0;")
        op('CltUn'+k,3,f"{s('int',1)} = {s(u,2)} < {s(u,3)} ? 1 : 0;")
        for n,o,x in (('Beq','==',t),('Bne','!=',t),('Blt','<',t),('Ble','<=',t),('Bgt','>',t),('Bge','>=',t),('BltUn','<',u),('BleUn','<=',u),('BgtUn','>',u),('BgeUn','>=',u)):
            br(n+k,3,f"{s(x,1)} {o} {s(x,2)}")
            if k=='I4':
                br(n+k+'Imm',3,f"{s(x,1)} {o} ({x})ip[2]")
        br('BrTrue'+k,2,f"{s(t,1)} != 0"); br('BrFalse'+k,2,f"{s(t,1)} == 0")
for n,o in (('Add','+'),('Mul','*'),('And','&'),('Shl','<<'),('Shr','>>')):
    op(n+'I4Imm',3,f"{s('int',1)} = {s('int',2)} {o} ip[3];")
ptr=s('nint',2)
for k,t in (('I1','sbyte'),('U1','byte'),('I2','short'),('U2','ushort'),('4','int'),('8','long')):
    d='long' if k=='8' else 'int'
    op('LdFld'+k,3,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; {s(d,1)} = *({t}*)(p + ip[3]); }}")
    op('LdElem'+k,3,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; uint i = {s('uint',3)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; {s(d,1)} = (({t}*)(p + 2 * IntPtr.Size))[i]; }}")
op('LdFldN',4,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; Buffer.MemoryCopy(p + ip[3], fp + ip[1], ip[4], ip[4]); }}")
for k,t in (('1','byte'),('2','short'),('4','int'),('8','long')):
    op('StFld'+k,3,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; *({t}*)(p + ip[2]) = {s(t,3)}; }}")
    op('StElem'+k,3,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; uint i = {s('uint',2)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; (({t}*)(p + 2 * IntPtr.Size))[i] = {s(t,3)}; }}")
op('StFldRef',3,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; Unsafe.AsRef<object>(p + ip[2]) = Unsafe.AsRef<object>(fp + ip[3]); }}")
op('StFldN',4,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; RuntimeAccess.CopyWithBarrier(p + ip[2], fp + ip[3], ip[4]); }}")
op('LdElemN',4,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; uint i = {s('uint',3)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; Buffer.MemoryCopy(p + 2 * IntPtr.Size + i * (nuint)ip[4], fp + ip[1], ip[4], ip[4]); }}")
op('StElemN',4,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; uint i = {s('uint',2)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; RuntimeAccess.CopyWithBarrier(p + 2 * IntPtr.Size + i * (nuint)ip[4], fp + ip[3], ip[4]); }}")
op('StElemRef',3,"Unsafe.AsRef<object[]>(fp + ip[1])[*(int*)(fp + ip[2])] = Unsafe.AsRef<object>(fp + ip[3]);")
op('LdElemA',4,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; uint i = {s('uint',3)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; {s('byte*',1)} = p + 2 * IntPtr.Size + i * (nuint)ip[4]; }}")
op('LdLen',2,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; {s('int',1)} = *(int*)(p + IntPtr.Size); }}")
op('LdFldA',3,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; {s('byte*',1)} = p + ip[3]; }}")
op('LdFrameA',2,f"{s('byte*',1)} = fp + ip[2];")
op('LdChar',3,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; uint i = {s('uint',3)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; {s('int',1)} = ((char*)(p + IntPtr.Size + 4))[i]; }}")
C={'I4':'int','U4':'uint','I8':'long','U8':'ulong','R4':'float','R8':'double'}
D={'I1':'sbyte','U1':'byte','I2':'short','U2':'ushort'}
for a,b in (('I4','I8'),('I4','R4'),('I4','R8'),('U4','I8'),('U4','R4'),('U4','R8'),('I8','I4'),('I8','R4'),('I8','R8'),('U8','R4'),('U8','R8'),('R4','R8'),('R8','R4'),('R4','I4'),('R8','I4'),('R4','U4'),('R8','U4'),('R4','I8'),('R8','I8'),('R4','U8'),('R8','U8')):
    op(f'Conv{a}{b}',2,f"{s(C[b],1)} = ({C[b]}){s(C[a],2)};")
for b in D: op(f'ConvI4{b}',2,f"{s('int',1)} = ({D[b]}){s('int',2)};")
op('SqrtR8',2,f"{s('double',1)} = Math.Sqrt({s('double',2)});")
special=[('Invalid',0),('LdStaticRef',3),('StStaticRef',3),('LdStaticRefA',3),('LdHostStatic',2),('StHostStatic',2),('LdData',2),
 ('Br',1),('Switch',2),('Ret',0),('RetMov4',1),('RetMov8',1),('RetMovN',2),('Call',2),('CallVirt',2),('CallHost',2),('CallHostVirt',2),('CallHostConstrained',3),('CallDelegate',2),
 ('NewObject',2),('NewString',2),('NewDelegate',3),('NewArray',3),('Box',3),('Unbox',3),('UnboxAny',3),('IsInst',3),('CastClass',3),('ZeroFrame',2),('InitObject',2),
 ('CopyBlock',3),('InitBlock',3),('LocAlloc',2),('InitClass',1),('InitArray',2),('ArrayCall',3),('ConvOvf',3),('CheckFinite',2),('Throw',1),('Rethrow',1),('SetRegion',2),('CallFinally',2),('EndFinally',1),('EndFilter',1)]
ops+=special
out="// Generated by gen-ops.py.\n\nusing System;\nusing System.Runtime.CompilerServices;\n\nnamespace NativeAot.Interpreter\n{\n    internal enum Op\n    {\n"
out+="".join(f"        {n},\n" for n,_ in ops)+"    }\n\n    internal static unsafe partial class Interpreter\n    {\n@LOOP@    }\n}\n"
loop=open('src/Loop.cs.in').read().replace('@CASES@',"\n".join(cases))
open('src/Loop.g.cs','w',newline='\n').write(out.replace('@LOOP@',loop))
