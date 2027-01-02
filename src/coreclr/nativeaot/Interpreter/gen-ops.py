# Generates src/Loop.g.cs and native/ops.g.h: the opcodes, and the cases of the loop in C. The bodies are written as C#
# and turned into C.
# Each instruction is an array of ints: the opcode, then the operands. An operand is the offset of a value in the frame,
# unless it says "imm" or "target". The result comes first.
ops=[]; cases=[]
bodies={}; conds={}
def op(name,n,body,loop=None):
    bodies[name]=(n,body)
    ops.append((name,n)); cases.append(f"                    case Op.{name}: {body} ip += {n+1}; continue;")
def br(name,n,cond):
    conds[name]=(n,cond)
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
for n,o in (('Div','/'),('Rem','%'),('Or','|'),('Xor','^')):
    op(n+'I4Imm',3,f"{s('int',1)} = {s('int',2)} {o} ip[3];")
op('ShrUnI4Imm',3,f"{s('uint',1)} = {s('uint',2)} >> ip[3];")
for n,o in (('Add','+'),('Sub','-'),('Mul','*'),('Div','/')):
    op(n+'R8K',4,f"{s('double',1)} = {s('double',2)} {o} KR8(ip + 3);")
op('RSubR8K',4,f"{s('double',1)} = KR8(ip + 3) - {s('double',2)};")
op('RDivR8K',4,f"{s('double',1)} = KR8(ip + 3) / {s('double',2)};")
# Branches on comparisons of floating-point numbers. "N": if the comparison is false.
FC=(('Ceq','=='),('Cgt','>'),('Clt','<'),('CgtUn','<='),('CltUn','>='))
for k,t in (('R4','float'),('R8','double')):
    for n,o in FC:
        inv=n.endswith('Un')
        br('Br'+n+k,3,f"{'!' if inv else ''}({s(t,1)} {o} {s(t,2)})"); br('BrN'+n+k,3,f"{'' if inv else '!'}({s(t,1)} {o} {s(t,2)})")
for n,o in FC:
    inv=n.endswith('Un')
    br('Br'+n+'R8K',4,f"{'!' if inv else ''}({s('double',1)} {o} KR8(ip + 2))"); br('BrN'+n+'R8K',4,f"{'' if inv else '!'}({s('double',1)} {o} KR8(ip + 2))")
# The end of a loop: adds to a local and compares it. The last operand is where to go if the loop ends.
for n,o in (('Blt','<'),('Ble','<='),('Bgt','>'),('Bge','>='),('Bne','!=')):
    for imm in (False,True):
        name='Add'+n+('I4Imm' if imm else 'I4')
        ops.append((name,5)); cases.append(f"                    case Op.{name}: if (({s('int',1)} += ip[2]) {o} {'ip[3]' if imm else s('int',3)}) ip = code + ip[4]; else ip = code + ip[5]; continue;")
for n,o in (('Blt','<'),('Ble','<=')):
    for imm in (False,True):
        name='AddV'+n+('I4Imm' if imm else 'I4')
        ops.append((name,5)); cases.append(f"                    case Op.{name}: if (({s('int',1)} += {s('int',2)}) {o} {'ip[3]' if imm else s('int',3)}) ip = code + ip[4]; else ip = code + ip[5]; continue;")
# Static fields and other things at a fixed address.
for k,t in (('4','int'),('8','long')):
    op('LdAbs'+k,3,f"{s(t,1)} = *({t}*)KPTR(ip + 2);")
    op('StAbs'+k,3,f"*({t}*)KPTR(ip + 1) = {s(t,3)};")
op('StAbsRef',3,f"Unsafe.AsRef<object>((void*)KPTR(ip + 1)) = Unsafe.AsRef<object>(fp + ip[3]);")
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
op('StFldN',4,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; Buffer.MemoryCopy(fp + ip[3], p + ip[2], ip[4], ip[4]); }}")
op('StFldNRef',4,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; RuntimeAccess.CopyWithBarrier(p + ip[2], fp + ip[3], ip[4]); }}")
op('LdElemN',4,f"{{ byte* p = {s('byte*',2)}; if (p == null) goto Null; uint i = {s('uint',3)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; Buffer.MemoryCopy(p + 2 * IntPtr.Size + i * (nuint)ip[4], fp + ip[1], ip[4], ip[4]); }}")
op('StElemN',4,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; uint i = {s('uint',2)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; Buffer.MemoryCopy(fp + ip[3], p + 2 * IntPtr.Size + i * (nuint)ip[4], ip[4], ip[4]); }}")
op('StElemNRef',4,f"{{ byte* p = {s('byte*',1)}; if (p == null) goto Null; uint i = {s('uint',2)}; if (i >= *(uint*)(p + IntPtr.Size)) goto Range; RuntimeAccess.CopyWithBarrier(p + 2 * IntPtr.Size + i * (nuint)ip[4], fp + ip[3], ip[4]); }}")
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
# Pairs of which the second instruction uses the result of the first: the operand, then the type if not the usual one.
import re
cmpI=['Blt','Ble','Bgt','Bge','Beq','Bne']
def pairs():
    for b in cmpI:
        for k in (1,2): yield 'LdElem4',b+'I4',k
        yield 'LdLen',b+'I4',2
        yield 'LdFld4',b+'I4',1; yield 'LdFld4',b+'I4',2; yield 'LdFld4',b+'I4Imm',1; yield 'LdElem4',b+'I4Imm',1
    for b in ('Beq','Bne','Blt','Bgt'): yield 'LdChar',b+'I4Imm',1
    for a in ('LdElem4','LdFld4','LdElemU1','LdFldU1','AndI4Imm','CeqI4','CgtI4','CltI4','CgtUnI4'):
        yield a,'BrTrueI4',1; yield a,'BrFalseI4',1
    yield 'LdFld8','BrTrueI8',1; yield 'LdFld8','BrFalseI8',1
    for a in ('LdElem4','LdFld4','MulI4Imm','MulI4','ShlI4Imm'): yield a,'AddI4',2; yield a,'AddI4',3
    for a in ('LdElemU1','LdChar','ShrI4Imm','XorI4','AndI4Imm'): yield a,'AddI4',3
    yield 'LdFld4','MulI4',3; yield 'LdElem4','MulI4',3; yield 'LdFld4','SubI4',3; yield 'LdFld4','SubI4',2
    yield 'LdFld4','AddI4Imm',2; yield 'MulI4Imm','AddI4Imm',2; yield 'ShrI4Imm','AndI4Imm',2; yield 'XorI4','MulI4Imm',2
    for a in ('ShrI4Imm','ShlI4Imm','LdChar','LdElemU1','ShrUnI4Imm'): yield a,'XorI4',3
    for a in ('AddI4','AddI4Imm','AndI4Imm','LdFld4','LdElem4'): yield a,'LdElem4',3
    yield 'AndI4Imm','LdElem8',3
    for a in ('LdFld4','LdFld8'):
        for b in ('LdFld4','LdFld8','LdElem4','LdElemU1','LdElem8','LdLen','LdFldU1'): yield a,b,2
    for a in ('LdElem4','LdElem8'):
        for b in ('LdFld4','LdFld8'): yield a,b,2
    for a in ('AddI4','AddI4Imm','SubI4','MulI4'): yield a,'StFld4',3; yield a,'StElem4',3
    for b in ('StElem1','StElem4','StFld1','StFld4'): yield 'Ldc4',b,3
    yield 'Ldc4','RetMov4',1
    yield 'LdElem4','StElem4',3; yield 'LdFld4','StFld4',3
    for a in ('AddI4','AddI4Imm','MulI4','LdFld4','LdElem4'): yield a,'RetMov4',1
    yield 'LdFld8','RetMov8',1
    for a in ('MulR8','MulR8K','ConvI4R8','LdFld8','LdElem8'):
        for k in (2,3): yield a,'AddR8',k; yield a,'SubR8',k; yield a,'MulR8',k
    yield 'ConvI4R8','DivR8',3; yield 'ConvI4R8','MulR8K',2; yield 'ConvI4R8','DivR8K',2; yield 'MulR8','MulR8K',2; yield 'SubR8','MulR8',2; yield 'SubR8','MulR8',3
    yield 'DivR8','SubR8K',2; yield 'DivR8','AddR8K',2
    for a in ('AddR8','SubR8','MulR8','MulR8K'): yield a,'StFld8',3; yield a,'StElem8',3
    yield 'AddR8','BrCltR8K',1; yield 'AddR8','BrCltR8',1; yield 'AddR8','BrCgtR8K',1
    for b in ('Clt','Cgt','CgtUn','CltUn'): yield 'LdFld8','Br'+b+'R8',2; yield 'LdFld8','BrN'+b+'R8',2
bodies['RetMov4']=(1,f"*(int*)fp = {s('int',1)};"); bodies['RetMov8']=(1,f"*(long*)fp = {s('long',1)};")
fused=[]; fuseMap=[]
def shift(x,m): return re.sub(r'ip\[(\d)\]',lambda q:f"ip[{m[int(q[1])]}]",re.sub(r'(K\w+)\(ip \+ (\d)\)',lambda q:f"{q[1]}(ip + {m[int(q[2])]})",x))
for a,b,k in dict.fromkeys(pairs()):
    na,ba=bodies[a]; isBr=b in conds; nb,bb=conds[b] if isBr else bodies[b]
    uses=re.search(r'\*\(([\w*]+)\*\)\(fp \+ ip\['+str(k)+r'\]\)',bb)[1]
    wide=re.match(r'.*?\*\((\w+)\*\)\(fp \+ ip\[1\]\) = ',ba)[1]
    t=wide
    if uses=='double' and wide=='long': ba=ba.replace('long','double'); t='double'
    if uses=='long' and t=='double' and b.startswith('St'): bb=bb.replace('long','double'); uses='double' # The bits, not the value.
    assert ('double' in (uses,t))==(uses==t=='double') and 'float' not in (uses,t),(a,b,uses,t)
    ma={i:i-1 for i in range(2,na+1)}; off=na-1; mb={}
    for i in range(1,nb+1):
        if i!=k: off+=1; mb[i]=off
    x=ba.replace(f"*({t}*)(fp + ip[1]) = ","r = ",1); assert 'r = ' in x
    x=shift(x,ma)
    value=f"(byte*)(nint)r" if uses=='byte*' else 'r' if uses==t else f"({uses})r"
    y=bb.replace(f"*({uses}*)(fp + ip[{k}])",value); assert f'ip[{k}]' not in y,(a,b,k,y)
    y=shift(y,mb); n=off; name=f"{a}_{b}_{k}"
    ops.append((name,n)); fused.append((name,a,b,k)); pre=f"{t} r; {x} "
    if isBr: cases.append(f"                    case Op.{name}: {{ {pre}if ({y}) ip = code + ip[{n}]; else ip += {n+1}; }} continue;")
    elif b.startswith('RetMov'): cases.append(f"                    case Op.{name}: {{ {pre}{y} }} return 0;")
    else: cases.append(f"                    case Op.{name}: {{ {pre}{y} }} ip += {n+1}; continue;")
special=[('Invalid',0),('LdHostStatic',2),('StHostStatic',2),('LdData',2),
 ('Br',1),('Switch',2),('Ret',0),('RetMov4',1),('RetMov8',1),('RetMovN',2),('Call',3),('CallVirt',3),('CallHost',2),('CallDirect',5),('CallHostVirt',3),('CallHostConstrained',8),('CallDelegate',4),
 ('NewObject',5),('NewString',2),('NewDelegate',3),('NewArray',5),('Box',8),('Unbox',5),('UnboxAny',9),('IsInst',5),('CastClass',5),('ZeroFrame',2),('InitObject',2),
 ('CopyBlock',3),('InitBlock',3),('LocAlloc',4),('InitClass',3),('Nop1',1),('InitArray',4),('ArrayCall',5),('ConvOvf',3),('CheckFinite',2),('Throw',1),('Rethrow',1),('SetRegion',2),('CallFinally',2),('EndFinally',1),('EndFilter',1),('CallAsync',2),('Fail',1),('CallPointer',3),('LdHostStaticA',2)]
ops+=special
fastSp=['Br','Switch','Ret','RetMov4','RetMov8','RetMovN','Call','CallVirt','CallHostVirt','CallDirect','CallDelegate','CallHost','CallHostConstrained','CallPointer','NewObject','NewArray','Box','UnboxAny','IsInst','CastClass','LdData','Nop1','ZeroFrame','SetRegion','CallFinally','EndFinally','EndFilter',
  'Unbox','InitObject','CopyBlock','InitBlock','LocAlloc','InitClass','InitArray','ArrayCall','ConvOvf','CheckFinite']
gen=[n for n,_ in ops[:len(ops)-len(special)]]
fast=gen+fastSp
names=['Invalid']+fast+['FirstSlow']+[n for n,_ in special if n not in fastSp and n!='Invalid']
out="// Generated by gen-ops.py.\n\nusing System;\nusing System.Runtime.CompilerServices;\n\nnamespace NativeAot.Interpreter\n{\n    internal enum Op\n    {\n"
out+="".join(f"        {n},\n" for n in names)+"    }\n\n    internal static unsafe partial class Interpreter\n    {\n@LOOP@    }\n}\n"
# The loop in C#, for what the one in C leaves. It runs at least one instruction.
top="""                if (!isFirst && *ip < (int)Op.FirstSlow)
                {
                    state->Ip = ip;
                    return -1;
                }
                isFirst = false;
"""
split="\n"+open('src/Loop.cs.in').read().replace('@TOP@',top)
lengths=dict(ops)
split+="\n        internal static readonly byte[] s_lengths = { "+", ".join(str(lengths.get(n,0)) for n in names)+" };\n"
split+="\n        /// <summary>Whether the last instruction of the pair has a result, which is its first operand.</summary>\n        internal static bool HasResult(Op op) => op is not ("+" or ".join("Op."+b for b in dict.fromkeys(b for _,a,b,k in fused if b in conds or b.startswith('St') or b.startswith('Ret')))+");\n"
split+="\n        /// <summary>Gets the instruction that does both, or \"Invalid\".</summary>\n        internal static Op Fuse(Op first, Op second, int operand) => (first, second, operand) switch\n        {\n"
split+="".join(f"            (Op.{a}, Op.{b}, {k}) => Op.{n},\n" for n,a,b,k in fused)+"            _ => Op.Invalid,\n        };\n"
open('src/Loop.g.cs','w',newline='\n').write(out.replace('@LOOP@',split))

# ---- C ----
fastCases=[]
for c in cases:
    n=re.match(r'\s*case Op\.(\w+):',c).group(1)
    if n in ('StFldRef','StElemRef','StAbsRef'): continue
    c=c.replace('goto Null;','FAIL(1)').replace('goto Range;','FAIL(2)').replace('return 0;','RETURN').strip()
    if re.match('AddV?B',n): assert c.endswith('continue;'); c=c[:-len('continue;')]+'TRAP continue;'
    else: c=re.sub(r'ip = code \+ ip\[(\d)\];',r'{ ip = code + ip[\1]; TRAP }',c)
    fastCases.append((n,c))
for c in """case Op.StFldRef: { byte* p = *(byte**)(fp + ip[1]); if (p == null) goto Leave; RhpCheckedAssignRef(p + ip[2], *(void**)(fp + ip[3])); } ip += 4; continue;
case Op.StAbsRef: RhpCheckedAssignRef(KPTR(ip + 1), *(void**)(fp + ip[3])); ip += 4; continue;
case Op.StElemRef: { byte* p = *(byte**)(fp + ip[1]); if (p == null) FAIL(1) uint i = *(uint*)(fp + ip[2]); if (i >= *(uint*)(p + IntPtr.Size)) FAIL(2) byte* value = *(byte**)(fp + ip[3]); if (value != null && *(void**)value != ELEMENT_TYPE(p) && ELEMENT_TYPE(p) != interp_object) { SLOW if (!is_assignable(stack, value, ELEMENT_TYPE(p))) { value = *(byte**)(fp + ip[3]); if (!HAS_COMPONENTS(value)) FAIL(6) goto Leave; } value = *(byte**)(fp + ip[3]); } RhpAssignRef(p + 2 * IntPtr.Size + i * IntPtr.Size, value); } ip += 4; continue;
case Op.Br: ip = code + ip[1]; TRAP continue;
case Op.Switch: { uint i = *(uint*)(fp + ip[1]); uint count = (uint)ip[2]; ip = i < count ? code + ip[3 + i] : ip + 3 + count; TRAP continue; }
case Op.Ret: RETURN
case Op.RetMov4: *(int*)fp = *(int*)(fp + ip[1]); RETURN
case Op.RetMov8: *(long*)fp = *(long*)(fp + ip[1]); RETURN
case Op.RetMovN: Buffer.MemoryCopy(fp + ip[1], fp, ip[2], ip[2]); RETURN
case Op.Call: CALL
case Op.CallVirt: CALL_VIRTUAL
case Op.CallHostVirt: CALL_VIRTUAL
case Op.CallDelegate: CALL_DELEGATE
case Op.CallHost: { uint8_t* args = fp + ip[1]; CALL_THUNK(0) } ip += 3; continue;
case Op.CallHostConstrained: { void* type = KPTR(ip + 4); if (type == null) goto Leave; VirtualTarget* found = FIND_VIRTUAL(type, ip[7]); if (!MATCHES(found, type, ip[7])) goto Leave; int isDone = call_boxed(stack, state->Alloc, HOST_CALL, fp + ip[1], found->Code, found->Target, found->Adjust, type, ip[6], ip[8]); CHECK_THROWN if (!isDone) goto Leave; } ip += 9; continue;
case Op.CallPointer: { void* pointer = *(void**)(fp + ip[1] + ip[3]); if (pointer == null) FAIL(1) PointerTarget* found = find_pointer(pointer); if (found == null) goto Leave; if (found->Method == null) { int isDone = call_host(stack, found->Call, fp + ip[1], null); CHECK_THROWN if (!isDone) goto Leave; ip += 4; continue; } NativeMethod* target = found->Method; INVOKE(target, , 4) } continue;
case Op.NewObject: { int size = ip[5]; AllocContext* context = ALLOC_CONTEXT; byte* p = context->Ptr; if (size != 0 && (size_t)(context->Limit - p) >= (size_t)size) { context->Ptr = p + size; *(void**)p = KPTR(ip + 3); *(byte**)(fp + ip[1]) = p; } else { SLOW NEW_OBJECT } } ip += 6; continue;
case Op.CallDirect: { byte* args = fp + ip[1]; if (ip[3] < 0 && *(void**)args == null) FAIL(1) CALL_HOST(ip[3], KPTR(ip + 4)) } ip += 6; continue;
case Op.NewArray: NEW_ARRAY ip += 6; continue;
case Op.Box: if (ip[8] != 0 && *(byte*)(fp + ip[2]) == 0) *(byte**)(fp + ip[1]) = null; else { int from = ip[2] + ip[8]; int size = ip[6]; AllocContext* context = ALLOC_CONTEXT; byte* p = context->Ptr; if (size != 0 && (size_t)(context->Limit - p) >= (size_t)size) { context->Ptr = p + size; *(void**)p = KPTR(ip + 4); STORE_VALUE(ip[7], fp + from, p + IntPtr.Size); *(byte**)(fp + ip[1]) = p; } else { SLOW NEW_BOX(from) } } ip += 9; continue;
case Op.Unbox: { byte* p = *(byte**)(fp + ip[2]); if (p == null) FAIL(1) void* type = KPTR(ip + 4); if (type == null || (*(void**)p != type && !same_primitive(*(void**)p, type))) goto Leave; *(byte**)(fp + ip[1]) = p + IntPtr.Size; } ip += 6; continue;
case Op.UnboxAny: if (ip[6] == KIND_REF) { CAST(FAIL(7)) } else { byte* p = *(byte**)(fp + ip[2]); void* type = KPTR(ip + 4); if (type == null) goto Leave; if (ip[8] != 0) { if (p != null && *(void**)p != type) goto Leave; byte* to = fp + ip[1]; ZERO(to, ip[9]); if (p != null) { copy_struct(to + ip[8], p + IntPtr.Size, ip[7]); *to = 1; } } else { if (p == null) FAIL(1) if (*(void**)p != type && !same_primitive(*(void**)p, type)) goto Leave; load_value(ip[6], ip[7], p + IntPtr.Size, fp + ip[1]); } } ip += 10; continue;
case Op.IsInst: CAST(p = null;) ip += 6; continue;
case Op.CastClass: CAST(FAIL(7)) ip += 6; continue;
case Op.InitObject: { byte* p = *(byte**)(fp + ip[1]); if (p == null) FAIL(1) ZERO(p, ip[2]); } ip += 3; continue;
case Op.CopyBlock: { byte* to = *(byte**)(fp + ip[1]); byte* from = *(byte**)(fp + ip[2]); uint size = *(uint*)(fp + ip[3]); if (size != 0 && (to == null || from == null)) FAIL(1) COPY(from, to, size, size); } ip += 4; continue;
case Op.InitBlock: { byte* to = *(byte**)(fp + ip[1]); uint size = *(uint*)(fp + ip[3]); if (size != 0 && to == null) FAIL(1) __builtin_memset(to, *(byte*)(fp + ip[2]), size); } ip += 4; continue;
case Op.LocAlloc: LOC_ALLOC ip += 5; continue;
case Op.InitClass: if (!(__atomic_load_n((const int*)KPTR(ip + 2) + 2, __ATOMIC_ACQUIRE) & CCTOR_DONE)) goto Leave; ip += 4; continue;
case Op.InitArray: { byte* p = *(byte**)(fp + ip[1]); if (p == null) FAIL(1) init_array(p, KPTR(ip + 3)); } ip += 5; continue;
case Op.ArrayCall: { int result = array_call(stack, ip, fp); if (result < 0) goto Leave; if (result != 0) FAIL(result) } ip += 6; continue;
case Op.ConvOvf: if (!convert_checked(fp + ip[1], fp + ip[2], ip[3])) FAIL(3) ip += 4; continue;
case Op.CheckFinite: { double value = *(double*)(fp + ip[2]); if (!__builtin_isfinite(value)) FAIL(5) *(double*)(fp + ip[1]) = value; } ip += 3; continue;
case Op.LdData: *(void**)(fp + ip[1]) = state->Method->Data[ip[2]]; ip += 3; continue;
case Op.Nop1: ip += 2; continue;
case Op.ZeroFrame: ZERO(fp + ip[1], ip[2]); ip += 3; continue;
case Op.SetRegion: *(int*)(fp + ip[1]) = ip[2]; ip += 3; continue;
case Op.CallFinally: *(int*)(fp + ip[2]) = (int)(ip + 3 - code); ip = code + ip[1]; continue;
case Op.EndFinally: { int next = *(int*)(fp + ip[1]); if (next < 0) EXIT(1); ip = code + next; continue; }
case Op.EndFilter: EXIT(*(int*)(fp + ip[1]) != 0 ? 3 : 2);""".split("\n"): fastCases.append((re.match(r'case Op\.(\w+)',c).group(1),c))
def c(n,x):
    x=re.sub(r'^case Op\.\w+: ?','',x)
    x=re.sub(r'checked\((.*?\)) ([+*-]) (\*\(.*?\]\))\);',lambda m: '@OVF@'+{'+':'add','-':'sub','*':'mul'}[m[2]]+'|'+m[1]+'|'+m[3]+'@',x)
    m=re.match(r'(\*\((\w+)\*\)\(fp \+ ip\[1\]\)) = @OVF@(\w+)\|(.*)\|(.*)@(.*)',x)
    if m: x=f"{{ {m[2]} r; if (__builtin_{m[3]}_overflow({m[4]}, {m[5]}, &r)) FAIL(3) {m[1]} = r; }}{m[6]}"
    m=re.match(r'(Div|Rem)(Un)?(I4|I8)$',n)
    if m:
        t={'I4':'int','I8':'long'}[m[3]]
        low='INT32_MIN' if t=='int' else 'INT64_MIN'
        both='' if m[2] else ' || (*(T*)(fp + ip[3]) == -1 && *(T*)(fp + ip[2]) == LOW)'
        checks='if (*(T*)(fp + ip[3]) == 0) FAIL(4) '
        if both: checks+='if (*(T*)(fp + ip[3]) == -1 && *(T*)(fp + ip[2]) == LOW) FAIL(3) '
        x=checks.replace('T*',t+'*').replace('LOW',low)+x
    m=re.match(r'Rem(R4|R8)$',n)
    if m: x=re.sub(r'= (\*\(.*?\]\)) % (\*\(.*?\]\));',lambda q:f"= __builtin_fmod{'f' if m[1]=='R4' else ''}({q[1]}, {q[2]});",x)
    m=re.match(r'Conv(R4|R8)(I4|U4|I8|U8)$',n)
    if m: x=f"*({C[m[2]]}*)(fp + ip[1]) = sat{m[1]}{m[2]}(*({C[m[1]]}*)(fp + ip[2])); ip += 3; continue;"
    if re.match(r'(Shl|Shr|ShrUn)(I4|I8)$',n): x=re.sub(r'(<<|>>) (\*\(int\*\)\(fp \+ ip\[3\]\))',r'\1 (\2 & '+('31' if 'I4' in n else '63')+')',x)
    if re.match(r'Sh[lr](Un)?I4Imm',n): x=re.sub(r'(<<|>>) ip\[(\d)\]',r'\1 (ip[\2] & 31)',x,count=1)
    x=x.replace('IntPtr.Size','(int)sizeof(void*)').replace('Math.Sqrt','__builtin_sqrt').replace('Buffer.MemoryCopy(','COPY(').replace('RuntimeAccess.CopyWithBarrier(','copy_barrier(stack, ')
    for a,b in (('ulong','uint64_t'),('ushort','uint16_t'),('uint','uint32_t'),('sbyte','int8_t'),('nuint','uintptr_t'),('byte','uint8_t'),('long','int64_t'),('char','uint16_t'),('nint','intptr_t')): x=re.sub(r'\b'+a+r'\b',b,x)
    return x
# The loop has next to no calls, as an engine for WebAssembly saves all its registers around each. So "interp_rare" runs
# what is only a call, and the slow part of others: what comes after "SLOW".
def rare(n,x): return n in ('CallHost','CallHostConstrained','CallPointer','NewArray','CopyBlock','InitBlock','LocAlloc','InitArray','ArrayCall','ConvOvf','CheckFinite') or 'CopyWithBarrier' in x or re.match(r'Rem(R4|R8)$|MulOvf.*I8',n) is not None
def has_slow_part(n,x): return 'SLOW' in x or n in ('Call','CallVirt','CallHostVirt','CallDelegate','CallDirect','UnboxAny','IsInst','CastClass')
o="/* Generated by gen-ops.py. */\n"+"".join(f"#define OP_{n} {i}\n" for i,n in enumerate(names))+f"#define OP_COUNT {len(names)}\n#define FAST_OPS(X) "+" ".join(f"X({n})" for n,x in fastCases if not rare(n,x))+"\n"
o+="#ifdef HOT_CASES\n"+"\n".join(f"CASE({n}) {c(n,x)}" for n,x in fastCases if not rare(n,x))+"\n#endif\n"
o+="#ifdef RARE_CASES\n"+"\n".join(f"CASE({n}) {c(n,x)}" for n,x in fastCases if rare(n,x) or has_slow_part(n,x))+"\n#endif\n"
open('native/ops.g.h','w',newline='\n').write(o)
# For the translator in C: the lengths, which second instructions have no result, and the pairs.
noResult=list(dict.fromkeys(b for _,a,b,k in fused if b in conds or b.startswith('St') or b.startswith('Ret')))
o="/* Generated by gen-ops.py. */\n"+"".join(f"#define OP_{n} {i}\n" for i,n in enumerate(names))
o+="static const unsigned char s_lengths[] = { "+", ".join(str(lengths.get(n,0)) for n in names)+" };\n"
o+="static int has_result(int op) { switch (op) { "+" ".join(f"case OP_{n}:" for n in noResult)+" return 0; } return 1; }\n"
o+="static int fuse(int first, int second, int operand) { switch (first << 12 | second << 2 | operand) {\n"
o+="".join(f"case OP_{a} << 12 | OP_{b} << 2 | {k}: return OP_{n};\n" for n,a,b,k in fused)+"} return OP_Invalid; }\n"
open('native/fuse.g.h','w',newline='\n').write(o)
print(len(fused),'pairs,',len(names),'instructions')
