// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NativeAot.Interpreter
{
    /// <summary>
    /// Translates IL to the bytecode of "Loop". The evaluation stack becomes frame slots, so an instruction like
    /// "a + b" on locals is one instruction without pushes and pops.
    /// </summary>
    internal sealed unsafe class Translator
    {
        private struct Entry
        {
            public Kind Kind;           // I4, I8, I, R4, R8, Ref, ByRef or Struct.
            public InterpType Type;     // Can be null for numbers.
            public int Offset;          // Its own slot.
            public int Alias;           // The local that it is a copy of, or -1. The copy is made when it is needed.
            public bool IsConst;
            public int Const;
            public bool IsWide;         // A constant of 64 bits.
            public long Bits;
            public int AddressOf;       // The address of this frame offset, or -1.
            public object Token;        // What "ldftn" or "ldtoken" pushed.
        }

        private readonly InterpMethod _method;
        private LoadedAssembly _assembly;
        private GenericContext _context;
        private readonly List<int> _code = new();
        private readonly List<object> _data = new();
        private readonly List<Entry> _stack = new();
        private readonly List<(int At, int IL)> _fixups = new();
        private readonly Dictionary<int, Entry[]> _labels = new();

        private InterpType[] _args, _locals;
        private int[] _argOffsets, _localOffsets;
        private bool[] _argAddressed, _localAddressed;
        private Clause[] _clauses = Array.Empty<Clause>();
        private int[] _codeAt;
        private bool[] _isTarget;
        private int _stackBase, _frameSize, _regionSlot;
        private int _lastResult = -1;   // Where the last instruction has its result operand.
        private int _offset;            // The IL offset of the current instruction.
        private int _next;              // The IL offset after the branch.
        private InterpType _constrained;
        private int _lastStart = -1;    // The last instruction, if the next one can become one with it.
        private int _addStart = -1;     // The last addition, which can become one with the branch at the end of a loop.
        private bool _isLeaf = true;
        private bool _isFieldNext;      // The next instruction is "ldfld".

        // The method whose IL is being read: an inlined one or "_method".
        private InterpMethod _current;
        private int _inlineDepth, _inlineArgs = -1;

        public Translator(InterpMethod method)
        {
            _method = _current = method;
            _assembly = method.Assembly;
            _context = method.Context;
        }

        private static readonly bool s_is32Bit = IntPtr.Size == 4;
        private static int Align8(int value) => (value + 7) & ~7;

        private static Kind StackKind(Kind kind) => kind switch
        {
            Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2 or Kind.U4 => Kind.I4,
            Kind.U8 => Kind.I8,
            Kind.U => Kind.I,
            _ => kind,
        };

        private static bool IsSmall(Kind kind) => kind is Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2;
        private static bool Is32(Kind kind) => kind is Kind.I4 or Kind.R4 || (s_is32Bit && kind is Kind.I or Kind.ByRef or Kind.Ref);

        public void Translate()
        {
            MethodDefinition definition = _assembly.Reader.GetMethodDefinition(_method.Handle);
            if (definition.RelativeVirtualAddress == 0)
                throw new NotSupportedException($"'{_method}' has no IL. Loaded assemblies cannot have P/Invokes.");
            MethodBodyBlock body = _assembly.Image.GetMethodBody(definition.RelativeVirtualAddress);

            // The frame: arguments, locals, slots for exception handling, evaluation stack.
            List<InterpType> args = new();
            if (!_method.IsStatic)
                args.Add(_method.Owner.IsValueType ? _method.Owner.MakeByRef() : _method.Owner);
            args.AddRange(_method.Parameters);
            _args = args.ToArray();
            int offset = 0;
            _argOffsets = Place(_args, ref offset);
            _method.ArgsSize = offset;
            _method.ZeroStart = offset;
            _locals = body.LocalSignature.IsNil ? Array.Empty<InterpType>()
                : [.. _assembly.Reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(_assembly.Signatures, _context)];
            _localOffsets = Place(_locals, ref offset);

            if (body.ExceptionRegions.Length != 0)
            {
                _regionSlot = offset;
                offset += 8;
                _clauses = new Clause[body.ExceptionRegions.Length];
                for (int i = 0; i < _clauses.Length; i++)
                {
                    ExceptionRegion region = body.ExceptionRegions[i];
                    _clauses[i] = new Clause
                    {
                        Kind = region.Kind,
                        TryStart = region.TryOffset,
                        TryEnd = region.TryOffset + region.TryLength,
                        HandlerStart = region.HandlerOffset,
                        HandlerEnd = region.HandlerOffset + region.HandlerLength,
                        FilterStart = region.FilterOffset,
                        CatchType = region.Kind == ExceptionRegionKind.Catch ? _assembly.ResolveType(region.CatchType, _context) : null,
                        Slot = offset,
                    };
                    offset += 8;
                }
            }
            _method.ZeroSize = offset - _method.ZeroStart;
            // Where a fast loop remembers the caller. The result is at the start of the frame, so this comes after it.
            _method.LinkOffset = Math.Max(offset, Align8(_method.ReturnType.Size));
            offset = _method.LinkOffset + 24;
            _stackBase = _frameSize = offset;

            byte[] il = body.GetILBytes();
            FindTargets(il);
            _codeAt = new int[il.Length + 1];
            fixed (byte* p = il)
            {
                BlobReader reader = new BlobReader(p, il.Length);
                bool reachable = true;
                while (reader.RemainingBytes > 0)
                {
                    _offset = reader.Offset;
                    StartInstruction(ref reachable);
                    _codeAt[_offset] = _code.Count;
                    int next = _offset;
                    try
                    {
                        reachable = Instruction(ref reader, reachable);
                    }
                    catch (Exception e) when (e is not (OutOfMemoryException or InsufficientExecutionStackException))
                    {
                        // Something that is not in the app or not supported. The code can still run if it does not get here.
                        Emit(Op.Fail, Data(e));
                        _constrained = null;
                        reachable = false;
                        reader.Offset = next;
                        Skip(ref reader);
                    }
                }
            }
            _codeAt[il.Length] = _code.Count;
            Emit(Op.Invalid);

            foreach ((int at, int target) in _fixups)
                _code[at] = _codeAt[target];
            for (int i = 0; i < _clauses.Length; i++)
            {
                _clauses[i].Handler = _codeAt[_clauses[i].HandlerStart];
                _clauses[i].StackSlot = _stackBase;
                if (_clauses[i].Kind == ExceptionRegionKind.Filter)
                    _clauses[i].Filter = _codeAt[_clauses[i].FilterStart];
            }

            _method.ArgOffsets = _argOffsets;
            // The fast loop reads this without the GC knowing.
            _method.Data = GC.AllocateArray<object>(Math.Max(1, _data.Count), pinned: true);
            _data.CopyTo(_method.Data);
            _method.IsLeaf = _isLeaf;
            _method.Clauses = _clauses.Length == 0 ? null : _clauses;
            _method.RegionSlot = _regionSlot;
            _method.FrameSize = Math.Max(_frameSize, Align8(_method.ReturnType.Size)) + 16;
            int* code = (int*)NativeMemory.Alloc((nuint)_code.Count, sizeof(int));
            _code.CopyTo(new Span<int>(code, _code.Count));
            if (Interpreter.s_dump)
                Dump(code, _code.Count);
            _method.Code = code; // Last: other threads look at this to see whether the method is ready.
        }

        private void Dump(int* code, int count)
        {
            System.Text.StringBuilder text = new();
            text.Append($"## {_method}\n");
            HashSet<int> targets = new();
            foreach ((int at, int target) in _fixups)
                targets.Add(code[at]);
            for (int i = 0; i < count;)
            {
                Op op = (Op)code[i];
                int length = op == Op.Switch ? 2 + code[i + 2] : Interpreter.s_lengths[(int)op];
                text.Append(targets.Contains(i) ? $"L{i,-4}" : $" {i,-4}").Append(op.ToString());
                for (int j = 1; j <= length; j++)
                    text.Append(' ').Append(code[i + j]);
                text.Append('\n');
                i += length + 1;
            }
            Console.Error.Write(text.ToString());
        }

        private static int[] Place(InterpType[] types, ref int offset)
        {
            int[] offsets = new int[types.Length];
            for (int i = 0; i < types.Length; i++)
            {
                offsets[i] = offset;
                offset += Align8(types[i].Size);
            }
            return offsets;
        }

        /// <summary>Finds the branch targets, and the locals whose address is taken.</summary>
        private void FindTargets(byte[] il)
        {
            _isTarget = new bool[il.Length + 1];
            _argAddressed = new bool[_args.Length];
            _localAddressed = new bool[_locals.Length];
            fixed (byte* p = il)
            {
                BlobReader reader = new BlobReader(p, il.Length);
                while (reader.RemainingBytes > 0)
                {
                    ILOpCode op = ReadOpCode(ref reader);
                    switch (op)
                    {
                        case ILOpCode.Ldloca_s: _localAddressed[reader.ReadByte()] = true; break;
                        case ILOpCode.Ldloca: _localAddressed[reader.ReadUInt16()] = true; break;
                        case ILOpCode.Ldarga_s: _argAddressed[reader.ReadByte()] = true; break;
                        case ILOpCode.Ldarga: _argAddressed[reader.ReadUInt16()] = true; break;
                        case ILOpCode.Switch:
                        {
                            int count = reader.ReadInt32();
                            int end = reader.Offset + 4 * count;
                            while (count-- > 0)
                                _isTarget[end + reader.ReadInt32()] = true;
                            break;
                        }
                        default:
                            if (op.IsBranch())
                            {
                                int delta = op.GetBranchOperandSize() == 1 ? reader.ReadSByte() : reader.ReadInt32();
                                _isTarget[reader.Offset + delta] = true;
                            }
                            else
                            {
                                reader.Offset += OperandSize(op);
                            }
                            break;
                    }
                }
            }
            foreach (Clause clause in _clauses)
            {
                _isTarget[clause.HandlerStart] = _isTarget[clause.TryStart] = true;
                if (clause.Kind == ExceptionRegionKind.Filter)
                    _isTarget[clause.FilterStart] = true;
            }
        }

        private static byte Peek(BlobReader reader, int offset)
        {
            reader.Offset += offset;
            return reader.ReadByte();
        }

        private static ILOpCode ReadOpCode(ref BlobReader reader)
        {
            int value = reader.ReadByte();
            return (ILOpCode)(value == 0xFE ? 0xFE00 | reader.ReadByte() : value);
        }

        private static void Skip(ref BlobReader reader)
        {
            ILOpCode op = ReadOpCode(ref reader);
            if (op == ILOpCode.Switch)
            {
                int count = reader.ReadInt32();
                reader.Offset += 4 * count;
            }
            else
            {
                reader.Offset += op.IsBranch() ? op.GetBranchOperandSize() : OperandSize(op);
            }
        }

        private static int OperandSize(ILOpCode op) => op switch
        {
            ILOpCode.Ldc_i8 or ILOpCode.Ldc_r8 => 8,
            ILOpCode.Ldarg_s or ILOpCode.Starg_s or ILOpCode.Ldloc_s or ILOpCode.Stloc_s or ILOpCode.Ldc_i4_s or ILOpCode.Unaligned => 1,
            ILOpCode.Ldarg or ILOpCode.Starg or ILOpCode.Ldloc or ILOpCode.Stloc => 2,
            ILOpCode.Ldc_i4 or ILOpCode.Ldc_r4 or ILOpCode.Jmp or ILOpCode.Call or ILOpCode.Calli or ILOpCode.Callvirt or ILOpCode.Cpobj or
            ILOpCode.Ldobj or ILOpCode.Ldstr or ILOpCode.Newobj or ILOpCode.Castclass or ILOpCode.Isinst or ILOpCode.Unbox or ILOpCode.Ldfld or
            ILOpCode.Ldflda or ILOpCode.Stfld or ILOpCode.Ldsfld or ILOpCode.Ldsflda or ILOpCode.Stsfld or ILOpCode.Stobj or ILOpCode.Box or
            ILOpCode.Newarr or ILOpCode.Ldelema or ILOpCode.Ldelem or ILOpCode.Stelem or ILOpCode.Unbox_any or ILOpCode.Refanyval or
            ILOpCode.Mkrefany or ILOpCode.Ldtoken or ILOpCode.Ldftn or ILOpCode.Ldvirtftn or ILOpCode.Initobj or ILOpCode.Constrained or
            ILOpCode.Sizeof => 4,
            _ => 0,
        };

        // ---- Blocks ----------------------------------------------------------------------------------------------

        private void StartInstruction(ref bool reachable)
        {
            if (!_isTarget[_offset])
                return;
            if (reachable)
            {
                Flush();
                SaveLabel(_offset);
            }
            _lastResult = _lastStart = -1;

            bool isHandler = false;
            foreach (Clause clause in _clauses)
            {
                if (clause.HandlerStart != _offset && !(clause.Kind == ExceptionRegionKind.Filter && clause.FilterStart == _offset))
                    continue;
                isHandler = true;
                _stack.Clear();
                if (clause.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
                    Push(Kind.Ref, clause.CatchType ?? InterpType.FromHost(typeof(Exception)));
            }
            if (!isHandler && !reachable)
            {
                _stack.Clear();
                if (_labels.TryGetValue(_offset, out Entry[] entries))
                    _stack.AddRange(entries);
            }
            reachable = true;
            _codeAt[_offset] = _code.Count;
        }

        private void SaveLabel(int target) => _labels.TryAdd(target, _stack.ToArray());

        /// <summary>The index of the innermost clause whose try block has the offset, plus one.</summary>
        private int RegionOf(int offset)
        {
            for (int i = 0; i < _clauses.Length; i++)
                if (offset >= _clauses[i].TryStart && offset < _clauses[i].TryEnd)
                    return i + 1;
            return 0;
        }

        private void EmitRegion(int offset) => Emit(Op.SetRegion, _regionSlot, RegionOf(offset));

        // ---- The evaluation stack --------------------------------------------------------------------------------

        private int Top => _stack.Count == 0 ? _stackBase : _stack[^1].Offset + Align8(SizeOf(_stack[^1]));

        private static int SizeOf(in Entry entry) => entry.Kind == Kind.Struct ? entry.Type.Size : 8;

        private int Push(Kind kind, InterpType type)
        {
            int offset = Top;
            _stack.Add(new Entry { Kind = StackKind(kind), Type = type, Offset = offset, Alias = -1, AddressOf = -1 });
            _frameSize = Math.Max(_frameSize, Top);
            return offset;
        }

        private int Push(InterpType type) => Push(type.Kind, type);

        private Entry Pop()
        {
            Entry entry = _stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            return entry;
        }

        /// <summary>Gets a frame offset that has the value, which can be that of a local.</summary>
        private int Use(in Entry entry)
        {
            if (entry.Alias >= 0)
                return entry.Alias;
            if (entry.IsWide)
                EmitLong(entry.Offset, entry.Bits);
            else if (entry.IsConst && !Is32(entry.Kind))
                EmitLong(entry.Offset, entry.Const);
            else if (entry.IsConst)
                Emit(Op.Ldc4, entry.Offset, entry.Const);
            else if (entry.AddressOf >= 0)
                Emit(Op.LdFrameA, entry.Offset, entry.AddressOf);
            return entry.Offset;
        }

        /// <summary>Puts a stack entry in its own slot.</summary>
        private void Materialize(int index)
        {
            Entry entry = _stack[index];
            int from = Use(entry);
            if (from != entry.Offset)
                EmitMove(entry.Kind, entry.Type, entry.Offset, from);
            entry.Alias = entry.AddressOf = -1;
            entry.IsConst = entry.IsWide = false;
            _stack[index] = entry;
            _lastResult = -1;
        }

        private void Flush(int from = 0)
        {
            for (int i = from; i < _stack.Count; i++)
                Materialize(i);
        }

        // ---- Emitting --------------------------------------------------------------------------------------------

        private void Emit(Op op, params ReadOnlySpan<int> operands)
        {
            if (op is Op.Call or Op.CallVirt or Op.CallHostVirt or Op.CallHostConstrained or Op.CallDelegate)
                _isLeaf = false;
            if (_lastStart >= 0 && TryFuse(op, operands))
                return;
            _lastStart = _code.Count;
            if (op is Op.AddI4 or Op.AddI4Imm)
                _addStart = _lastStart;
            _code.Add((int)op);
            _lastResult = _code.Count;
            foreach (int operand in operands)
                _code.Add(operand);
        }

        /// <summary>
        /// Makes one instruction of the last one and this one, if this one is the only one to use the result of the
        /// last one. That saves the jump between them and the trip through the frame.
        /// </summary>
        private bool TryFuse(Op op, ReadOnlySpan<int> operands)
        {
            Op first = (Op)_code[_lastStart];
            int length = Interpreter.s_lengths[(int)first];
            if (length == 0)
                return false;
            int value = _code[_lastStart + 1];
            if (value < _stackBase)
                return false;
            for (int i = 0; i < Math.Min(3, operands.Length); i++)
            {
                if (operands[i] != value)
                    continue;
                Op both = Interpreter.Fuse(first, op, i + 1);
                if (both == Op.Invalid)
                    continue;
                bool isOverwritten = Interpreter.HasResult(op) && operands[0] == value;
                for (int j = Interpreter.HasResult(op) ? 1 : 0; j < operands.Length; j++)
                    if (j != i && operands[j] == value)
                        return false;
                foreach (Entry entry in _stack)
                    if (entry.Alias == value || (entry.Offset == value && entry.Alias < 0 && !entry.IsConst && !entry.IsWide && entry.AddressOf < 0 && !isOverwritten))
                        return false;
                _code[_lastStart] = (int)both;
                _code.RemoveAt(_lastStart + 1);
                _lastResult = _code.Count;
                for (int j = 0; j < operands.Length; j++)
                    if (j != i)
                        _code.Add(operands[j]);
                _lastStart = -1;
                return true;
            }
            return false;
        }

        private void EmitMove(Kind kind, InterpType type, int to, int from)
        {
            if (kind == Kind.Struct)
                Emit(Op.MovN, to, from, type.Size);
            else
                Emit(Is32(kind) ? Op.Mov4 : Op.Mov8, to, from);
        }

        private void EmitLong(int to, long value) => Emit(Op.Ldc8, to, (int)value, (int)(value >> 32));
        private void EmitAddress(int to, nint value) => EmitLong(to, s_is32Bit ? (uint)(int)value : value);

        private int Data(object value)
        {
            for (int i = 0; i < _data.Count; i++)
                if (ReferenceEquals(_data[i], value))
                    return i;
            _data.Add(value);
            return _data.Count - 1;
        }

        private void EmitTarget(int target)
        {
            _fixups.Add((_code.Count, target));
            _code.Add(0);
            _lastStart = -1;
        }

        // ---- Instructions ----------------------------------------------------------------------------------------

        /// <summary>Returns whether the next instruction can be reached from this one.</summary>
        private bool Instruction(ref BlobReader reader, bool reachable)
        {
            ILOpCode op = ReadOpCode(ref reader);
            if (!reachable)
            {
                // Dead code. Its stack is not known, so skip it.
                reader.Offset = _offset;
                Skip(ref reader);
                return false;
            }
            if (_clauses.Length != 0 && IsRegionStart(_offset))
                EmitRegion(_offset);

            // Then a struct does not have to be copied.
            _isFieldNext = !_isTarget[reader.Offset + OperandSize(op)] && reader.RemainingBytes > OperandSize(op) && Peek(reader, OperandSize(op)) == (byte)ILOpCode.Ldfld;
            switch (op)
            {
                case ILOpCode.Nop or ILOpCode.Break or ILOpCode.Volatile or ILOpCode.Tail or ILOpCode.Readonly: return true;
                case ILOpCode.Unaligned: reader.ReadByte(); return true;
                case ILOpCode.Constrained: _constrained = ReadType(ref reader); return true;

                case >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3: LoadArg(op - ILOpCode.Ldarg_0); return true;
                case ILOpCode.Ldarg_s: LoadArg(reader.ReadByte()); return true;
                case ILOpCode.Ldarg: LoadArg(reader.ReadUInt16()); return true;
                case ILOpCode.Starg_s: { int i = reader.ReadByte(); StoreFrame(_args[i], _argOffsets[i]); return true; }
                case ILOpCode.Starg: { int i = reader.ReadUInt16(); StoreFrame(_args[i], _argOffsets[i]); return true; }
                case ILOpCode.Ldarga_s: PushAddressOf(_argOffsets[reader.ReadByte()]); return true;
                case ILOpCode.Ldarga: PushAddressOf(_argOffsets[reader.ReadUInt16()]); return true;
                case >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3: LoadLocal(op - ILOpCode.Ldloc_0); return true;
                case ILOpCode.Ldloc_s: LoadLocal(reader.ReadByte()); return true;
                case ILOpCode.Ldloc: LoadLocal(reader.ReadUInt16()); return true;
                case >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3: { int i = op - ILOpCode.Stloc_0; StoreFrame(_locals[i], _localOffsets[i]); return true; }
                case ILOpCode.Stloc_s: { int i = reader.ReadByte(); StoreFrame(_locals[i], _localOffsets[i]); return true; }
                case ILOpCode.Stloc: { int i = reader.ReadUInt16(); StoreFrame(_locals[i], _localOffsets[i]); return true; }
                case ILOpCode.Ldloca_s: PushAddressOf(_localOffsets[reader.ReadByte()]); return true;
                case ILOpCode.Ldloca: PushAddressOf(_localOffsets[reader.ReadUInt16()]); return true;

                case ILOpCode.Ldnull: PushWide(Kind.Ref, 0); return true;
                case >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8: PushConst((int)op - (int)ILOpCode.Ldc_i4_0); return true;
                case ILOpCode.Ldc_i4_s: PushConst(reader.ReadSByte()); return true;
                case ILOpCode.Ldc_i4: PushConst(reader.ReadInt32()); return true;
                case ILOpCode.Ldc_i8: PushWide(Kind.I8, reader.ReadInt64()); return true;
                case ILOpCode.Ldc_r4: Emit(Op.Ldc4, Push(Kind.R4, null), BitConverter.SingleToInt32Bits(reader.ReadSingle())); return true;
                case ILOpCode.Ldc_r8: PushWide(Kind.R8, BitConverter.DoubleToInt64Bits(reader.ReadDouble())); return true;
                case ILOpCode.Ldstr: { string s = _assembly.GetString(reader.ReadInt32()); Emit(Op.LdData, Push(Kind.Ref, InterpType.FromHost(typeof(string))), Data(s)); return true; }

                case ILOpCode.Dup:
                {
                    Entry top = _stack[^1];
                    PushCopy(top);
                    return true;
                }
                case ILOpCode.Pop: Pop(); return true;

                case ILOpCode.Add: Binary(Op.AddI4); return true;
                case ILOpCode.Sub: Binary(Op.SubI4); return true;
                case ILOpCode.Mul: Binary(Op.MulI4); return true;
                case ILOpCode.Div: Binary(Op.DivI4, _stack[^1].Const is not (0 or -1) ? Op.DivI4Imm : 0); return true;
                case ILOpCode.Rem: Binary(Op.RemI4, _stack[^1].Const is not (0 or -1) ? Op.RemI4Imm : 0); return true;
                case ILOpCode.Div_un: BinaryInt(Op.DivUnI4, Op.DivUnI8); return true;
                case ILOpCode.Rem_un: BinaryInt(Op.RemUnI4, Op.RemUnI8); return true;
                case ILOpCode.And: BinaryInt(Op.AndI4, Op.AndI8, Op.AndI4Imm); return true;
                case ILOpCode.Or: BinaryInt(Op.OrI4, Op.OrI8, Op.OrI4Imm); return true;
                case ILOpCode.Xor: BinaryInt(Op.XorI4, Op.XorI8, Op.XorI4Imm); return true;
                case ILOpCode.Add_ovf: BinaryInt(Op.AddOvfI4, Op.AddOvfI8); return true;
                case ILOpCode.Add_ovf_un: BinaryInt(Op.AddOvfUnI4, Op.AddOvfUnI8); return true;
                case ILOpCode.Sub_ovf: BinaryInt(Op.SubOvfI4, Op.SubOvfI8); return true;
                case ILOpCode.Sub_ovf_un: BinaryInt(Op.SubOvfUnI4, Op.SubOvfUnI8); return true;
                case ILOpCode.Mul_ovf: BinaryInt(Op.MulOvfI4, Op.MulOvfI8); return true;
                case ILOpCode.Mul_ovf_un: BinaryInt(Op.MulOvfUnI4, Op.MulOvfUnI8); return true;
                case ILOpCode.Shl: Shift(Op.ShlI4, Op.ShlI8, Op.ShlI4Imm); return true;
                case ILOpCode.Shr: Shift(Op.ShrI4, Op.ShrI8, Op.ShrI4Imm); return true;
                case ILOpCode.Shr_un: Shift(Op.ShrUnI4, Op.ShrUnI8, Op.ShrUnI4Imm); return true;
                case ILOpCode.Neg: { Entry a = Pop(); int from = Use(a); Emit(a.Kind switch { Kind.R4 => Op.NegR4, Kind.R8 => Op.NegR8, _ => Is32(a.Kind) ? Op.NegI4 : Op.NegI8 }, Push(a.Kind, null), from); return true; }
                case ILOpCode.Not: { Entry a = Pop(); int from = Use(a); Emit(Is32(a.Kind) ? Op.NotI4 : Op.NotI8, Push(a.Kind, null), from); return true; }

                case ILOpCode.Ceq: Compare(Op.CeqI4, Op.CeqI8, Op.CeqR4, Op.CeqR8); return true;
                case ILOpCode.Cgt: Compare(Op.CgtI4, Op.CgtI8, Op.CgtR4, Op.CgtR8); return true;
                case ILOpCode.Cgt_un: Compare(Op.CgtUnI4, Op.CgtUnI8, Op.CgtUnR4, Op.CgtUnR8); return true;
                case ILOpCode.Clt: Compare(Op.CltI4, Op.CltI8, Op.CltR4, Op.CltR8); return true;
                case ILOpCode.Clt_un: Compare(Op.CltUnI4, Op.CltUnI8, Op.CltUnR4, Op.CltUnR8); return true;

                case ILOpCode.Br_s or ILOpCode.Br: { int target = ReadTarget(ref reader, op); Flush(); SaveLabel(target); Emit(Op.Br); EmitTarget(target); return false; }
                case ILOpCode.Brtrue_s or ILOpCode.Brtrue: BranchIf(ReadTarget(ref reader, op), true); return true;
                case ILOpCode.Brfalse_s or ILOpCode.Brfalse: BranchIf(ReadTarget(ref reader, op), false); return true;
                case ILOpCode.Beq_s or ILOpCode.Beq: Branch(ReadTarget(ref reader, op), Op.BeqI4, Op.BeqI8, Op.CeqR4, true); return true;
                case ILOpCode.Bne_un_s or ILOpCode.Bne_un: Branch(ReadTarget(ref reader, op), Op.BneI4, Op.BneI8, Op.CeqR4, false); return true;
                case ILOpCode.Blt_s or ILOpCode.Blt: Branch(ReadTarget(ref reader, op), Op.BltI4, Op.BltI8, Op.CltR4, true); return true;
                case ILOpCode.Ble_s or ILOpCode.Ble: Branch(ReadTarget(ref reader, op), Op.BleI4, Op.BleI8, Op.CgtUnR4, false); return true;
                case ILOpCode.Bgt_s or ILOpCode.Bgt: Branch(ReadTarget(ref reader, op), Op.BgtI4, Op.BgtI8, Op.CgtR4, true); return true;
                case ILOpCode.Bge_s or ILOpCode.Bge: Branch(ReadTarget(ref reader, op), Op.BgeI4, Op.BgeI8, Op.CltUnR4, false); return true;
                case ILOpCode.Blt_un_s or ILOpCode.Blt_un: Branch(ReadTarget(ref reader, op), Op.BltUnI4, Op.BltUnI8, Op.CltUnR4, true); return true;
                case ILOpCode.Ble_un_s or ILOpCode.Ble_un: Branch(ReadTarget(ref reader, op), Op.BleUnI4, Op.BleUnI8, Op.CgtR4, false); return true;
                case ILOpCode.Bgt_un_s or ILOpCode.Bgt_un: Branch(ReadTarget(ref reader, op), Op.BgtUnI4, Op.BgtUnI8, Op.CgtUnR4, true); return true;
                case ILOpCode.Bge_un_s or ILOpCode.Bge_un: Branch(ReadTarget(ref reader, op), Op.BgeUnI4, Op.BgeUnI8, Op.CltR4, false); return true;
                case ILOpCode.Switch:
                {
                    int count = reader.ReadInt32();
                    int end = reader.Offset + 4 * count;
                    Entry value = Pop();
                    Flush();
                    int from = Use(value);
                    Emit(Op.Switch, from, count);
                    while (count-- > 0)
                    {
                        int target = end + reader.ReadInt32();
                        SaveLabel(target);
                        EmitTarget(target);
                    }
                    return true;
                }

                case ILOpCode.Ret: Return(); return false;
                case ILOpCode.Throw: Emit(Op.Throw, Use(Pop())); return false;
                case ILOpCode.Rethrow: Emit(Op.Rethrow, _clauses[HandlerOf(_offset)].Slot); return false;
                case ILOpCode.Endfinally: Emit(Op.EndFinally, _clauses[HandlerOf(_offset)].Slot); return false;
                case ILOpCode.Endfilter: Emit(Op.EndFilter, Use(Pop())); return false;
                case ILOpCode.Leave_s or ILOpCode.Leave: Leave(ReadTarget(ref reader, op)); return false;

                case ILOpCode.Ldind_i1: Indirect(Kind.I1); return true;
                case ILOpCode.Ldind_u1: Indirect(Kind.U1); return true;
                case ILOpCode.Ldind_i2: Indirect(Kind.I2); return true;
                case ILOpCode.Ldind_u2: Indirect(Kind.U2); return true;
                case ILOpCode.Ldind_i4 or ILOpCode.Ldind_u4: Indirect(Kind.I4); return true;
                case ILOpCode.Ldind_i8: Indirect(Kind.I8); return true;
                case ILOpCode.Ldind_i: Indirect(Kind.I); return true;
                case ILOpCode.Ldind_r4: Indirect(Kind.R4); return true;
                case ILOpCode.Ldind_r8: Indirect(Kind.R8); return true;
                case ILOpCode.Ldind_ref: Indirect(Kind.Ref); return true;
                case ILOpCode.Ldobj: { InterpType type = ReadType(ref reader); LoadField(Pop(), type, 0); return true; }
                case ILOpCode.Stind_i1: StoreIndirect(Kind.I1); return true;
                case ILOpCode.Stind_i2: StoreIndirect(Kind.I2); return true;
                case ILOpCode.Stind_i4: StoreIndirect(Kind.I4); return true;
                case ILOpCode.Stind_i8: StoreIndirect(Kind.I8); return true;
                case ILOpCode.Stind_i: StoreIndirect(Kind.I); return true;
                case ILOpCode.Stind_r4: StoreIndirect(Kind.R4); return true;
                case ILOpCode.Stind_r8: StoreIndirect(Kind.R8); return true;
                case ILOpCode.Stind_ref: StoreIndirect(Kind.Ref); return true;
                case ILOpCode.Stobj: { InterpType type = ReadType(ref reader); Entry value = Pop(); StoreField(Pop(), value, type, 0); return true; }
                case ILOpCode.Cpobj: { InterpType type = ReadType(ref reader); LoadField(Pop(), type, 0); Entry value = Pop(); StoreField(Pop(), value, type, 0); return true; }
                case ILOpCode.Initobj:
                {
                    InterpType type = ReadType(ref reader);
                    Entry address = Pop();
                    if (address.AddressOf >= 0)
                        Emit(Op.ZeroFrame, address.AddressOf, type.Size);
                    else
                        Emit(Op.InitObject, Use(address), type.Size);
                    return true;
                }
                case ILOpCode.Cpblk: { Entry size = Pop(), from = Pop(), to = Pop(); Emit(Op.CopyBlock, Use(to), Use(from), Use(size)); return true; }
                case ILOpCode.Initblk: { Entry size = Pop(), value = Pop(), to = Pop(); int t = Use(to), v = Use(value), s = Use(size); Emit(Op.InitBlock, t, v, s); return true; }
                case ILOpCode.Localloc: { int size = Use(Pop()); Emit(Op.LocAlloc, Push(Kind.I, null), size); return true; }
                case ILOpCode.Sizeof: PushConst(ReadType(ref reader).Size); return true;

                case ILOpCode.Ldfld:
                {
                    InterpField field = ReadField(ref reader);
                    Entry from = Pop();
                    if (field.IsStatic)
                        LoadStatic(field);
                    else if (from.Kind == Kind.Struct)
                        LoadFrameField(Use(from) + field.Offset, field.Type);
                    else
                        LoadField(from, field.Type, field.Offset);
                    return true;
                }
                case ILOpCode.Ldflda:
                {
                    InterpField field = ReadField(ref reader);
                    Entry from = Pop();
                    if (from.AddressOf >= 0)
                        PushAddressOf(from.AddressOf + field.Offset);
                    else
                    {
                        int address = Use(from);
                        Emit(Op.LdFldA, Push(Kind.ByRef, null), address, field.Offset);
                    }
                    return true;
                }
                case ILOpCode.Stfld:
                {
                    InterpField field = ReadField(ref reader);
                    Entry value = Pop(), to = Pop();
                    StoreField(to, value, field.Type, field.Offset);
                    return true;
                }
                case ILOpCode.Ldsfld: LoadStatic(ReadField(ref reader)); return true;
                case ILOpCode.Ldsflda: LoadStaticAddress(ReadField(ref reader)); return true;
                case ILOpCode.Stsfld: StoreStatic(ReadField(ref reader)); return true;

                case ILOpCode.Newarr: { InterpType type = ReadType(ref reader).MakeArray(1); int length = Use(Pop()); EmitNewArray(Push(type), type, length); return true; }
                case ILOpCode.Ldlen: { int from = Use(Pop()); Emit(Op.LdLen, Push(Kind.I4, null), from); return true; } // Never negative, so it can become an I8 later.
                case ILOpCode.Ldelem_i1: LoadElement(Kind.I1, null); return true;
                case ILOpCode.Ldelem_u1: LoadElement(Kind.U1, null); return true;
                case ILOpCode.Ldelem_i2: LoadElement(Kind.I2, null); return true;
                case ILOpCode.Ldelem_u2: LoadElement(Kind.U2, null); return true;
                case ILOpCode.Ldelem_i4 or ILOpCode.Ldelem_u4: LoadElement(Kind.I4, null); return true;
                case ILOpCode.Ldelem_i8: LoadElement(Kind.I8, null); return true;
                case ILOpCode.Ldelem_i: LoadElement(Kind.I, null); return true;
                case ILOpCode.Ldelem_r4: LoadElement(Kind.R4, null); return true;
                case ILOpCode.Ldelem_r8: LoadElement(Kind.R8, null); return true;
                case ILOpCode.Ldelem_ref: LoadElement(Kind.Ref, null); return true;
                case ILOpCode.Ldelem: { InterpType type = ReadType(ref reader); LoadElement(type.Kind, type); return true; }
                case ILOpCode.Stelem_i1: StoreElement(Kind.I1, null); return true;
                case ILOpCode.Stelem_i2: StoreElement(Kind.I2, null); return true;
                case ILOpCode.Stelem_i4: StoreElement(Kind.I4, null); return true;
                case ILOpCode.Stelem_i8: StoreElement(Kind.I8, null); return true;
                case ILOpCode.Stelem_i: StoreElement(Kind.I, null); return true;
                case ILOpCode.Stelem_r4: StoreElement(Kind.R4, null); return true;
                case ILOpCode.Stelem_r8: StoreElement(Kind.R8, null); return true;
                case ILOpCode.Stelem_ref: StoreElement(Kind.Ref, null); return true;
                case ILOpCode.Stelem: { InterpType type = ReadType(ref reader); StoreElement(type.Kind, type); return true; }
                case ILOpCode.Ldelema:
                {
                    InterpType type = ReadType(ref reader);
                    Entry index = Pop(), array = Pop();
                    int a = Use(array), i = Use(index);
                    Emit(Op.LdElemA, Push(Kind.ByRef, null), a, i, type.Size);
                    return true;
                }

                case ILOpCode.Box: { InterpType type = ReadType(ref reader); if (type.IsValueType) { int from = Use(Pop()); EmitBox(Push(Kind.Ref, type), from, type); } return true; }
                case ILOpCode.Unbox: { InterpType type = ReadType(ref reader); int from = Materialized(Pop()); Emit(Op.Unbox, Push(Kind.ByRef, type), from, Data(type)); return true; }
                case ILOpCode.Unbox_any: { InterpType type = ReadType(ref reader); int from = Use(Pop()); EmitUnboxAny(Push(type), from, type); return true; }
                case ILOpCode.Isinst: { InterpType type = ReadType(ref reader); int from = Use(Pop()); EmitCast(Op.IsInst, Push(Kind.Ref, type), from, type); return true; }
                case ILOpCode.Castclass: { InterpType type = ReadType(ref reader); int from = Use(Pop()); EmitCast(Op.CastClass, Push(Kind.Ref, type), from, type); return true; }

                case ILOpCode.Ldtoken:
                {
                    EntityHandle handle = MetadataTokens.EntityHandle(reader.ReadInt32());
                    bool isField = handle.Kind == HandleKind.FieldDefinition ||
                        (handle.Kind == HandleKind.MemberReference && _assembly.Reader.GetMemberReference((MemberReferenceHandle)handle).GetKind() == MemberReferenceKind.Field);
                    if (isField)
                    {
                        InterpField field = _assembly.ResolveField(handle, _context);
                        EmitAddress(Push(Kind.I, null), 0);
                        SetToken(field);
                    }
                    else
                    {
                        InterpType type = _assembly.ResolveType(handle, _context);
                        EmitAddress(Push(InterpType.FromHost(typeof(RuntimeTypeHandle))), type.MethodTable);
                        SetToken(type);
                    }
                    _lastResult = -1;
                    return true;
                }
                case ILOpCode.Ldftn:
                {
                    object method = ReadMethod(ref reader);
                    EmitAddress(Push(Kind.I, null), FunctionPointers.Get(method));
                    SetToken(new FunctionReference { Method = method });
                    return true;
                }
                case ILOpCode.Ldvirtftn:
                {
                    object method = ReadMethod(ref reader);
                    Pop();
                    EmitAddress(Push(Kind.I, null), 0);
                    SetToken(new FunctionReference { Method = method, IsVirtual = true });
                    return true;
                }

                case ILOpCode.Calli:
                {
                    StandaloneSignatureHandle handle = (StandaloneSignatureHandle)MetadataTokens.EntityHandle(reader.ReadInt32());
                    MethodSignature<InterpType> signature = _assembly.Reader.GetStandaloneSignature(handle).DecodeMethodSignature(_assembly.Signatures, _context);
                    if (signature.Header.CallingConvention is not (SignatureCallingConvention.Default or SignatureCallingConvention.VarArgs))
                        throw new NotSupportedException("The interpreter cannot call native function pointers.");
                    InterpType[] parameters = [.. signature.ParameterTypes, InterpType.FromHost(typeof(nint))];
                    int start = PrepareArguments(parameters, signature.Header.IsInstance);
                    int size = signature.Header.IsInstance ? 8 : 0;
                    foreach (InterpType parameter in signature.ParameterTypes)
                        size += Align8(parameter.Size);
                    Emit(Op.CallPointer, start, Data(new PointerSignature { ReturnType = signature.ReturnType, ArgsSize = size }));
                    PushResult(signature.ReturnType);
                    return true;
                }
                case ILOpCode.Call: Call(ReadMethod(ref reader), false); return true;
                case ILOpCode.Callvirt: Call(ReadMethod(ref reader), true); return true;
                case ILOpCode.Newobj: NewObject(ReadMethod(ref reader)); return true;

                case ILOpCode.Ckfinite: { Entry value = Pop(); int from = ToFloat(value, Kind.R8); Emit(Op.CheckFinite, Push(Kind.R8, null), from); return true; }
                default:
                    if (Convert(op))
                        return true;
                    throw new NotSupportedException($"The interpreter does not support the IL instruction '{op}' yet (in '{_method}').");
            }
        }

        private bool IsRegionStart(int offset)
        {
            foreach (Clause clause in _clauses)
                if (clause.TryStart == offset || clause.HandlerStart == offset || (clause.Kind == ExceptionRegionKind.Filter && clause.FilterStart == offset) || clause.TryEnd == offset)
                    return true;
            return false;
        }

        private void SetToken(object token)
        {
            Entry entry = Pop();
            entry.Token = token;
            _stack.Add(entry);
        }

        private int Materialized(in Entry entry)
        {
            _stack.Add(entry);
            Materialize(_stack.Count - 1);
            Pop();
            return entry.Offset;
        }

        private InterpType ReadType(ref BlobReader reader) => _assembly.ResolveType(MetadataTokens.EntityHandle(reader.ReadInt32()), _context);
        private object ReadMethod(ref BlobReader reader) => _assembly.ResolveMethod(MetadataTokens.EntityHandle(reader.ReadInt32()), _context);
        private InterpField ReadField(ref BlobReader reader) => _assembly.ResolveField(MetadataTokens.EntityHandle(reader.ReadInt32()), _context);

        private int ReadTarget(ref BlobReader reader, ILOpCode op)
        {
            int delta = op.GetBranchOperandSize() == 1 ? reader.ReadSByte() : reader.ReadInt32();
            _next = reader.Offset;
            return _next + delta;
        }

        // ---- Loads and stores ------------------------------------------------------------------------------------

        private void LoadArg(int index)
        {
            if (_inlineArgs >= 0 && !_argAddressed[index])
                PushCopy(_stack[_inlineArgs + index]);
            else
                LoadFrame(_args[index], _argOffsets[index], _argAddressed[index]);
        }

        /// <summary>Pushes a value that is on the stack already. What is above a value never outlives it, so the copy can wait.</summary>
        private void PushCopy(Entry entry)
        {
            if (entry.Alias < 0 && !entry.IsConst && !entry.IsWide && entry.AddressOf < 0)
                entry.Alias = entry.Offset;
            entry.Offset = Top;
            _stack.Add(entry);
            _frameSize = Math.Max(_frameSize, Top);
        }

        private void PushWide(Kind kind, long bits)
        {
            Push(kind, null);
            Entry entry = Pop();
            entry.IsWide = true;
            entry.Bits = bits;
            _stack.Add(entry);
        }

        private void LoadLocal(int index) => LoadFrame(_locals[index], _localOffsets[index], _localAddressed[index]);

        private void LoadFrame(InterpType type, int from, bool isAddressed)
        {
            int to = Push(type);
            if (!isAddressed || (type.Kind == Kind.Struct && _isFieldNext))
            {
                // The copy is only made if something writes to the local while this is on the stack.
                Entry entry = Pop();
                entry.Alias = from;
                _stack.Add(entry);
                return;
            }
            LoadFrameValue(type, to, from);
        }

        // Something else can have written a small integer through its address, so only its own bytes count.
        private void LoadFrameValue(InterpType type, int to, int from)
        {
            switch (type.Kind)
            {
                case Kind.I1: Emit(Op.LdFrameI1, to, from); break;
                case Kind.U1: Emit(Op.LdFrameU1, to, from); break;
                case Kind.I2: Emit(Op.LdFrameI2, to, from); break;
                case Kind.U2: Emit(Op.LdFrameU2, to, from); break;
                default: EmitMove(StackKind(type.Kind), type, to, from); break;
            }
        }

        private void LoadFrameField(int from, InterpType type) => LoadFrameValue(type, Push(type), from);

        private void PushAddressOf(int offset)
        {
            Push(Kind.ByRef, null);
            Entry entry = Pop();
            entry.AddressOf = offset;
            _stack.Add(entry);
        }

        private void PushConst(int value)
        {
            Push(Kind.I4, null);
            Entry entry = Pop();
            entry.IsConst = true;
            entry.Const = value;
            _stack.Add(entry);
        }

        /// <summary>Converts a value where IL does so implicitly, and gets a slot that has it.</summary>
        private int UseAs(Entry entry, InterpType type)
        {
            switch (type.Kind)
            {
                case Kind.R4 or Kind.R8:
                    return ToFloat(entry, type.Kind);
                case Kind.I or Kind.U when entry.Kind == Kind.I4 && !s_is32Bit:
                {
                    int from = Use(entry);
                    Emit(Op.ConvI4I8, entry.Offset, from);
                    return entry.Offset;
                }
                case Kind.I1 or Kind.U1 or Kind.I2 or Kind.U2 when entry.Type != type && !(entry.IsConst && Fits(entry.Const, type.Kind)):
                {
                    int from = Use(entry);
                    Emit(type.Kind switch { Kind.I1 => Op.ConvI4I1, Kind.U1 => Op.ConvI4U1, Kind.I2 => Op.ConvI4I2, _ => Op.ConvI4U2 }, entry.Offset, from);
                    return entry.Offset;
                }
            }
            return Use(entry);
        }

        private static bool Fits(int value, Kind kind) => kind switch
        {
            Kind.I1 => value == (sbyte)value,
            Kind.U1 => value == (byte)value,
            Kind.I2 => value == (short)value,
            _ => value == (ushort)value,
        };

        private int ToFloat(Entry entry, Kind kind)
        {
            int from = Use(entry);
            if (entry.Kind == kind)
                return from;
            Emit(kind == Kind.R4 ? Op.ConvR8R4 : Op.ConvR4R8, entry.Offset, from);
            return entry.Offset;
        }

        private void StoreFrame(InterpType type, int to)
        {
            // Copies of the old value that are still on the stack have to be made now.
            Entry value = Pop();
            for (int i = 0; i < _stack.Count; i++)
                if (_stack[i].Alias == to)
                    Materialize(i);

            if (value.IsConst && type.Kind != Kind.Struct && Is32(StackKind(type.Kind)) && (!IsSmall(type.Kind) || Fits(value.Const, type.Kind)))
            {
                Emit(Op.Ldc4, to, value.Const);
                _lastResult = -1;
                return;
            }
            if (value.IsWide && StackKind(type.Kind) == value.Kind)
            {
                EmitLong(to, value.Bits);
                _lastResult = -1;
                return;
            }
            int last = _lastResult;
            int count = _code.Count;
            int from = UseAs(value, type);
            if (count != _code.Count)
                last = _lastResult;
            if (from == to)
                return;
            if (from == value.Offset && last >= 0 && _code[last] == from && type.Kind != Kind.Struct)
                _code[last] = to;
            else
                EmitMove(StackKind(type.Kind), type, to, from);
            _lastResult = -1;
        }

        private void Indirect(Kind kind) => LoadField(Pop(), KindType(kind), 0);

        private static InterpType KindType(Kind kind) => InterpType.FromHost(kind switch
        {
            Kind.I1 => typeof(sbyte),
            Kind.U1 => typeof(byte),
            Kind.I2 => typeof(short),
            Kind.U2 => typeof(ushort),
            Kind.I4 => typeof(int),
            Kind.I8 => typeof(long),
            Kind.I => typeof(nint),
            Kind.R4 => typeof(float),
            Kind.R8 => typeof(double),
            _ => typeof(object),
        });

        private void LoadField(Entry from, InterpType type, int offset)
        {
            if (from.AddressOf >= 0)
            {
                LoadFrameField(from.AddressOf + offset, type);
                return;
            }
            int address = Use(from);
            int to = Push(type);
            switch (type.Kind)
            {
                case Kind.I1: Emit(Op.LdFldI1, to, address, offset); break;
                case Kind.U1: Emit(Op.LdFldU1, to, address, offset); break;
                case Kind.I2: Emit(Op.LdFldI2, to, address, offset); break;
                case Kind.U2: Emit(Op.LdFldU2, to, address, offset); break;
                case Kind.Struct: Emit(Op.LdFldN, to, address, offset, type.Size); break;
                default: Emit(Is32(StackKind(type.Kind)) ? Op.LdFld4 : Op.LdFld8, to, address, offset); break;
            }
        }

        private void StoreIndirect(Kind kind)
        {
            Entry value = Pop();
            StoreField(Pop(), value, KindType(kind), 0);
        }

        private void StoreField(Entry to, Entry value, InterpType type, int offset)
        {
            // The address comes first on the stack, so using it can't touch the slot of the value.
            int address = to.AddressOf >= 0 ? 0 : Use(to);
            int from = UseAs(value, type);
            _lastResult = -1;
            if (to.AddressOf >= 0)
            {
                int target = to.AddressOf + offset;
                switch (type.Kind)
                {
                    case Kind.I1 or Kind.U1: Emit(Op.StFrame1, target, from); break;
                    case Kind.I2 or Kind.U2: Emit(Op.StFrame2, target, from); break;
                    default: EmitMove(StackKind(type.Kind), type, target, from); break;
                }
            }
            else
            {
                switch (type.Kind)
                {
                    case Kind.I1 or Kind.U1: Emit(Op.StFld1, address, offset, from); break;
                    case Kind.I2 or Kind.U2: Emit(Op.StFld2, address, offset, from); break;
                    case Kind.Ref: Emit(Op.StFldRef, address, offset, from); break;
                    case Kind.Struct: Emit(Op.StFldN, address, offset, from, type.Size); break;
                    default: Emit(Is32(StackKind(type.Kind)) ? Op.StFld4 : Op.StFld8, address, offset, from); break;
                }
            }
            _lastResult = -1;
        }

        private void LoadElement(Kind kind, InterpType type)
        {
            Entry index = Pop(), array = Pop();
            int a = Use(array), i = Use(index);
            type ??= kind == Kind.Ref ? array.Type?.Element : KindType(kind);
            int to = type == null ? Push(kind, null) : Push(type);
            switch (kind)
            {
                case Kind.I1: Emit(Op.LdElemI1, to, a, i); break;
                case Kind.U1: Emit(Op.LdElemU1, to, a, i); break;
                case Kind.I2: Emit(Op.LdElemI2, to, a, i); break;
                case Kind.U2: Emit(Op.LdElemU2, to, a, i); break;
                case Kind.Struct: Emit(Op.LdElemN, to, a, i, type.Size); break;
                default: Emit(Is32(StackKind(kind)) ? Op.LdElem4 : Op.LdElem8, to, a, i); break;
            }
        }

        private void StoreElement(Kind kind, InterpType type)
        {
            Entry value = Pop(), index = Pop(), array = Pop();
            int a = Use(array), i = Use(index), from = UseAs(value, type ?? KindType(kind));
            switch (kind)
            {
                case Kind.I1 or Kind.U1: Emit(Op.StElem1, a, i, from); break;
                case Kind.I2 or Kind.U2: Emit(Op.StElem2, a, i, from); break;
                case Kind.Ref: Emit(Op.StElemRef, a, i, from); break;
                case Kind.Struct: Emit(Op.StElemN, a, i, from, type.Size); break;
                default: Emit(Is32(StackKind(kind)) ? Op.StElem4 : Op.StElem8, a, i, from); break;
            }
            _lastResult = -1;
        }

        // ---- Static fields ---------------------------------------------------------------------------------------

        private void EmitInitClass(InterpType type)
        {
            if (type.IsInterpreted && type != _current.Owner)
            {
                type.Load();
                if (!type.CctorDone)
                    Emit(Op.InitClass, Data(type));
            }
            else if (type == _current.Owner && !type.CctorDone && _current.IsStatic && _current.Name != ".cctor")
            {
                Emit(Op.InitClass, Data(type));
            }
            _lastResult = -1;
        }

        private void LoadStatic(InterpField field)
        {
            if (field.Host != null)
            {
                Emit(Op.LdHostStatic, Push(field.Type), Data(field));
                return;
            }
            if (field.Type.Kind == Kind.Ref)
            {
                EmitInitClass(field.Owner);
                EmitAbsolute(s_is32Bit ? Op.LdAbs4 : Op.LdAbs8, AddressOfReference(field), Push(field.Type));
                return;
            }
            if (field.StaticAddress != 0 && !IsSmall(field.Type.Kind) && field.Type.Kind != Kind.Struct)
            {
                EmitInitClass(field.Owner);
                EmitAbsolute(Is32(StackKind(field.Type.Kind)) ? Op.LdAbs4 : Op.LdAbs8, field.StaticAddress, Push(field.Type));
                return;
            }
            LoadStaticAddress(field);
            LoadField(Pop(), field.Type, 0);
        }

        // The array is pinned.
        private static nint AddressOfReference(InterpField field) => (nint)Unsafe.AsPointer(ref field.Owner.StaticRefs[field.StaticIndex]);

        private void EmitAbsolute(Op op, nint address, int slot)
        {
            int low = (int)address, high = (int)((long)address >> 32);
            if (op is Op.LdAbs4 or Op.LdAbs8)
                Emit(op, slot, low, high);
            else
                Emit(op, low, high, slot);
        }

        private void LoadStaticAddress(InterpField field)
        {
            if (field.Host != null)
            {
                if (!field.Host.IsInitOnly)
                    throw new NotSupportedException($"Interpreted code cannot use the address of the static field '{field.Owner}.{field.Name}' of the app.");
                Emit(Op.LdHostStaticA, Push(Kind.ByRef, null), Data(field));
                return;
            }
            EmitInitClass(field.Owner);
            if (field.StaticAddress != 0)
            {
                EmitAddress(Push(Kind.ByRef, null), field.StaticAddress);
            }
            else if (field.Type.Kind == Kind.Ref)
            {
                EmitAddress(Push(Kind.ByRef, null), AddressOfReference(field));
            }
            else
            {
                field.Owner.InitializeStaticStructs();
                int to = Push(Kind.ByRef, null);
                EmitAbsolute(s_is32Bit ? Op.LdAbs4 : Op.LdAbs8, AddressOfReference(field), to);
                Emit(Op.LdFldA, to, to, IntPtr.Size);
            }
        }

        private void StoreStatic(InterpField field)
        {
            Entry value = Pop();
            if (field.Host != null)
            {
                int host = UseAs(value, field.Type);
                Emit(Op.StHostStatic, Data(field), host);
                return;
            }
            EmitInitClass(field.Owner);
            int from = UseAs(value, field.Type);
            if (field.Type.Kind == Kind.Ref)
            {
                EmitAbsolute(Op.StAbsRef, AddressOfReference(field), from);
                _lastResult = -1;
                return;
            }
            if (field.StaticAddress != 0 && !IsSmall(field.Type.Kind) && field.Type.Kind != Kind.Struct)
            {
                EmitAbsolute(Is32(StackKind(field.Type.Kind)) ? Op.StAbs4 : Op.StAbs8, field.StaticAddress, from);
                _lastResult = -1;
                return;
            }
            _stack.Add(value);
            LoadStaticAddress(field);
            Entry address = Pop();
            Pop();
            value.IsConst = value.IsWide = false;
            value.AddressOf = -1;
            value.Alias = from == value.Offset ? -1 : from;
            if (IsSmall(field.Type.Kind) || field.Type.Kind is Kind.R4 or Kind.R8 or Kind.I or Kind.U)
            {
                value.Type = field.Type;
                value.Kind = StackKind(field.Type.Kind);
            }
            StoreField(address, value, field.Type, 0);
        }

        // ---- Arithmetic ------------------------------------------------------------------------------------------

        private void Binary(Op op, Op immediate = 0)
        {
            Entry b = Pop(), a = Pop();
            Kind kind = ResultKind(a.Kind, b.Kind);
            if (op is Op.AddI4 or Op.MulI4 && (a.IsConst || a.IsWide) && !b.IsConst && !b.IsWide)
                (a, b) = (b, a);
            if (kind == Kind.R8 && a.Kind == b.Kind && (a.IsWide || b.IsWide) && op != Op.RemI4)
            {
                // Two constants are not worth the trouble: the C# compiler computes those.
                Op constant = op switch
                {
                    Op.AddI4 => Op.AddR8K,
                    Op.SubI4 => b.IsWide ? Op.SubR8K : Op.RSubR8K,
                    Op.MulI4 => Op.MulR8K,
                    _ => b.IsWide ? Op.DivR8K : Op.RDivR8K,
                };
                int operand = Use(b.IsWide ? a : b);
                long bits = b.IsWide ? b.Bits : a.Bits;
                Emit(constant, Push(kind, null), operand, (int)bits, (int)(bits >> 32));
                return;
            }
            if (immediate != 0 && b.IsConst && Is32(kind))
            {
                int dividend = Use(a);
                Emit(immediate, Push(kind, null), dividend, b.Const);
                return;
            }
            if (kind is Kind.R4 or Kind.R8)
            {
                int fa = ToFloat(a, kind), fb = ToFloat(b, kind);
                Emit(FloatOp(op, kind), Push(kind, null), fa, fb);
                return;
            }
            if (b.IsConst && Is32(kind) && op is Op.AddI4 or Op.SubI4 or Op.MulI4 && b.IsConst)
            {
                int from = Use(a);
                Emit(op == Op.MulI4 ? Op.MulI4Imm : Op.AddI4Imm, Push(kind, null), from, op == Op.SubI4 ? -b.Const : b.Const);
                return;
            }
            (int ia, int ib) = Integers(a, b, kind);
            Emit(Is32(kind) ? op : op + (Op.AddI8 - Op.AddI4), Push(kind, null), ia, ib);
        }

        private static Op FloatOp(Op op, Kind kind) => op + (kind == Kind.R4 ? Op.AddR4 - Op.AddI4 : Op.AddR8 - Op.AddI4);

        private static Kind ResultKind(Kind a, Kind b)
        {
            if (a == Kind.R8 || b == Kind.R8)
                return Kind.R8;
            if (a == Kind.R4)
                return Kind.R4;
            if (a == Kind.ByRef || b == Kind.ByRef)
                return a == b ? Kind.I : Kind.ByRef;
            return a == Kind.I4 ? b : a;
        }

        private (int, int) Integers(Entry a, Entry b, Kind kind) => (ToWidth(a, kind), ToWidth(b, kind));

        private int ToWidth(Entry entry, Kind kind)
        {
            int from = Use(entry);
            if (Is32(entry.Kind) == Is32(kind) || entry.IsConst && !Is32(entry.Kind))
                return from;
            Emit(Op.ConvI4I8, entry.Offset, from);
            return entry.Offset;
        }

        private void BinaryInt(Op op4, Op op8, Op immediate = 0)
        {
            Entry b = Pop(), a = Pop();
            Kind kind = ResultKind(a.Kind, b.Kind);
            if (immediate != 0 && a.IsConst && !b.IsConst)
                (a, b) = (b, a); // "And", "or" and "xor".
            if (immediate != 0 && b.IsConst && Is32(kind))
            {
                int from = Use(a);
                Emit(immediate, Push(kind, null), from, b.Const);
                return;
            }
            (int ia, int ib) = Integers(a, b, kind);
            InterpType type = a.Type == b.Type && op4 is Op.AndI4 or Op.OrI4 or Op.XorI4 ? a.Type : null;
            Emit(Is32(kind) ? op4 : op8, Push(kind, type), ia, ib);
        }

        private void Shift(Op op4, Op op8, Op immediate)
        {
            Entry b = Pop(), a = Pop();
            if (immediate != 0 && b.IsConst && Is32(a.Kind))
            {
                int value = Use(a);
                Emit(immediate, Push(a.Kind, null), value, b.Const);
                return;
            }
            int from = Use(a), amount = Use(b);
            Emit(Is32(a.Kind) ? op4 : op8, Push(a.Kind, null), from, amount);
        }

        private void Compare(Op i4, Op i8, Op r4, Op r8)
        {
            Entry b = Pop(), a = Pop();
            int ia, ib;
            Op op;
            if (a.Kind is Kind.R4 or Kind.R8)
            {
                Kind kind = ResultKind(a.Kind, b.Kind);
                (ia, ib) = (ToFloat(a, kind), ToFloat(b, kind));
                op = kind == Kind.R4 ? r4 : r8;
            }
            else
            {
                Kind kind = WiderOf(a.Kind, b.Kind);
                (ia, ib) = Integers(a, b, kind);
                op = Is32(kind) ? i4 : i8;
            }
            Emit(op, Push(Kind.I4, InterpType.FromHost(typeof(bool))), ia, ib);
        }

        private static Kind WiderOf(Kind a, Kind b) => Is32(a) ? b : a;

        private void Branch(int target, Op i4, Op i8, Op r4, bool floatSense)
        {
            Entry b = Pop(), a = Pop();
            Flush();
            SaveLabel(target);
            if (a.Kind is Kind.R4 or Kind.R8)
            {
                Kind kind = ResultKind(a.Kind, b.Kind);
                // For each type the branches are in this order, each followed by the one for the opposite.
                int index = 2 * (r4 switch { Op.CeqR4 => 0, Op.CgtR4 => 1, Op.CltR4 => 2, Op.CgtUnR4 => 3, _ => 4 }) + (floatSense ? 0 : 1);
                if (b.IsWide && kind == Kind.R8 && a.Kind == Kind.R8)
                {
                    Emit(Op.BrCeqR8K + index, Use(a), (int)b.Bits, (int)(b.Bits >> 32));
                }
                else
                {
                    int fa = ToFloat(a, kind), fb = ToFloat(b, kind);
                    Emit((kind == Kind.R4 ? Op.BrCeqR4 : Op.BrCeqR8) + index, fa, fb);
                }
            }
            else
            {
                Kind kind = WiderOf(a.Kind, b.Kind);
                if (b.IsConst && Is32(kind))
                {
                    Emit(i4 + 1, Use(a), b.Const); // The variants with a constant follow in the enum.
                }
                else
                {
                    (int ia, int ib) = Integers(a, b, kind);
                    Emit(Is32(kind) ? i4 : i8, ia, ib);
                }
            }
            EmitTarget(target);
            _lastResult = -1;
            if (target <= _offset)
                EndLoop(i4);
        }

        /// <summary>
        /// Makes one instruction of "i += n; if (i &lt; count) goto start". The first round of the loop jumps to the
        /// comparison, so that stays there too.
        /// </summary>
        private void EndLoop(Op i4)
        {
            int compare = _code.Count - 4, add = compare - 4;
            if (add < 0 || _addStart != add || _inlineArgs >= 0)
                return;
            int local = _code[add + 1];
            if (_code[add + 2] != local && (_code[add] != (int)Op.AddI4 || _code[add + 3] != local))
                return;
            if (_code[compare + 1] != local || ((Op)_code[compare] != i4 && (Op)_code[compare] != i4 + 1))
                return;
            bool isConst = (Op)_code[compare] == i4 + 1;
            int step = _code[add + 2] == local ? _code[add + 3] : _code[add + 2];
            Op both = i4 switch
            {
                Op.BltI4 => Op.AddBltI4,
                Op.BleI4 => Op.AddBleI4,
                Op.BgtI4 => Op.AddBgtI4,
                Op.BgeI4 => Op.AddBgeI4,
                Op.BneI4 => Op.AddBneI4,
                _ => Op.Invalid,
            };
            if ((Op)_code[add] == Op.AddI4)
                both = i4 switch { Op.BltI4 => Op.AddVBltI4, Op.BleI4 => Op.AddVBleI4, _ => Op.Invalid };
            if (both == Op.Invalid)
                return;
            int[] old = [.. _code[compare..]];
            int target = _fixups[^1].IL;
            _fixups.RemoveAt(_fixups.Count - 1);
            _code.RemoveRange(add, 8);
            _code.Add((int)(isConst ? both + 1 : both));
            _code.AddRange([local, step, old[2]]);
            EmitTarget(target);
            EmitTarget(_next);
            for (int i = 0; i <= _offset; i++)
                if (_codeAt[i] == compare)
                    _codeAt[i] = _code.Count;
            _code.AddRange([old[0], old[1], old[2]]);
            EmitTarget(target);
            _addStart = -1;
        }

        private void BranchIf(int target, bool sense)
        {
            Entry value = Pop();
            Flush();
            SaveLabel(target);
            int from = Use(value);
            bool is32 = Is32(value.Kind);
            Emit(sense ? (is32 ? Op.BrTrueI4 : Op.BrTrueI8) : is32 ? Op.BrFalseI4 : Op.BrFalseI8, from);
            EmitTarget(target);
            _lastResult = -1;
        }

        private bool Convert(ILOpCode op)
        {
            (Kind to, bool isUnsigned, bool isChecked) = op switch
            {
                ILOpCode.Conv_i1 => (Kind.I1, false, false),
                ILOpCode.Conv_u1 => (Kind.U1, false, false),
                ILOpCode.Conv_i2 => (Kind.I2, false, false),
                ILOpCode.Conv_u2 => (Kind.U2, false, false),
                ILOpCode.Conv_i4 => (Kind.I4, false, false),
                ILOpCode.Conv_u4 => (Kind.U4, false, false),
                ILOpCode.Conv_i8 => (Kind.I8, false, false),
                ILOpCode.Conv_u8 => (Kind.U8, false, false),
                ILOpCode.Conv_i => (Kind.I, false, false),
                ILOpCode.Conv_u => (Kind.U, false, false),
                ILOpCode.Conv_r4 => (Kind.R4, false, false),
                ILOpCode.Conv_r8 => (Kind.R8, false, false),
                ILOpCode.Conv_r_un => (Kind.R8, true, false),
                ILOpCode.Conv_ovf_i1 => (Kind.I1, false, true),
                ILOpCode.Conv_ovf_u1 => (Kind.U1, false, true),
                ILOpCode.Conv_ovf_i2 => (Kind.I2, false, true),
                ILOpCode.Conv_ovf_u2 => (Kind.U2, false, true),
                ILOpCode.Conv_ovf_i4 => (Kind.I4, false, true),
                ILOpCode.Conv_ovf_u4 => (Kind.U4, false, true),
                ILOpCode.Conv_ovf_i8 => (Kind.I8, false, true),
                ILOpCode.Conv_ovf_u8 => (Kind.U8, false, true),
                ILOpCode.Conv_ovf_i => (Kind.I, false, true),
                ILOpCode.Conv_ovf_u => (Kind.U, false, true),
                ILOpCode.Conv_ovf_i1_un => (Kind.I1, true, true),
                ILOpCode.Conv_ovf_u1_un => (Kind.U1, true, true),
                ILOpCode.Conv_ovf_i2_un => (Kind.I2, true, true),
                ILOpCode.Conv_ovf_u2_un => (Kind.U2, true, true),
                ILOpCode.Conv_ovf_i4_un => (Kind.I4, true, true),
                ILOpCode.Conv_ovf_u4_un => (Kind.U4, true, true),
                ILOpCode.Conv_ovf_i8_un => (Kind.I8, true, true),
                ILOpCode.Conv_ovf_u8_un => (Kind.U8, true, true),
                ILOpCode.Conv_ovf_i_un => (Kind.I, true, true),
                ILOpCode.Conv_ovf_u_un => (Kind.U, true, true),
                _ => default,
            };
            if (to == Kind.Void)
                return false;

            Entry value = Pop();
            Kind width = to switch
            {
                Kind.I => s_is32Bit ? Kind.I4 : Kind.I8,
                Kind.U => s_is32Bit ? Kind.U4 : Kind.U8,
                _ => to,
            };
            Kind from = value.Kind is Kind.R4 or Kind.R8 ? value.Kind : Is32(value.Kind) ? Kind.I4 : Kind.I8;
            if (value.IsConst && from == Kind.I4 && !isChecked && !isUnsigned && width is Kind.I8 or Kind.U8 or Kind.R8 && value.IsConst)
            {
                PushWide(to, width switch { Kind.I8 => value.Const, Kind.U8 => (uint)value.Const, _ => BitConverter.DoubleToInt64Bits(value.Const) });
                return true;
            }
            int source = Use(value);
            InterpType type = IsSmall(to) ? KindType(to) : null;

            if (isChecked)
            {
                Kind sourceKind = isUnsigned ? (from == Kind.I4 ? Kind.U4 : from == Kind.I8 ? Kind.U8 : from) : from;
                Emit(Op.ConvOvf, Push(to, type), source, (int)sourceKind | ((int)width << 8));
                return true;
            }

            int target = Push(to, type);
            switch (from, width)
            {
                case (Kind.R4 or Kind.R8, Kind.R4 or Kind.R8):
                    if (from == width)
                        Emit(from == Kind.R4 ? Op.Mov4 : Op.Mov8, target, source);
                    else
                        Emit(from == Kind.R4 ? Op.ConvR4R8 : Op.ConvR8R4, target, source);
                    break;
                case (Kind.R4, Kind.I8): Emit(Op.ConvR4I8, target, source); break;
                case (Kind.R8, Kind.I8): Emit(Op.ConvR8I8, target, source); break;
                case (Kind.R4, Kind.U8): Emit(Op.ConvR4U8, target, source); break;
                case (Kind.R8, Kind.U8): Emit(Op.ConvR8U8, target, source); break;
                case (Kind.R4, Kind.U4): Emit(Op.ConvR4U4, target, source); break;
                case (Kind.R8, Kind.U4): Emit(Op.ConvR8U4, target, source); break;
                case (Kind.R4 or Kind.R8, _):
                    Emit(from == Kind.R4 ? Op.ConvR4I4 : Op.ConvR8I4, target, source);
                    if (IsSmall(width))
                        EmitNarrow(width, target, target);
                    break;
                case (Kind.I4, Kind.I8): Emit(Op.ConvI4I8, target, source); break;
                case (Kind.I4, Kind.U8): Emit(Op.ConvU4I8, target, source); break;
                case (Kind.I4, Kind.R4): Emit(isUnsigned ? Op.ConvU4R4 : Op.ConvI4R4, target, source); break;
                case (Kind.I4, Kind.R8): Emit(isUnsigned ? Op.ConvU4R8 : Op.ConvI4R8, target, source); break;
                case (Kind.I8, Kind.R4): Emit(isUnsigned ? Op.ConvU8R4 : Op.ConvI8R4, target, source); break;
                case (Kind.I8, Kind.R8): Emit(isUnsigned ? Op.ConvU8R8 : Op.ConvI8R8, target, source); break;
                case (Kind.I4, Kind.I4 or Kind.U4):
                case (Kind.I8, Kind.I8 or Kind.U8):
                    // Nothing changes, so this can stay a copy of a local.
                    Pop();
                    value.Kind = StackKind(to);
                    value.Type = null;
                    value.Token = null;
                    if (!value.IsConst && value.AddressOf < 0)
                    {
                        _stack.Add(value);
                        return true;
                    }
                    value.IsConst = value.IsWide = false;
                    value.AddressOf = -1;
                    _stack.Add(value);
                    break;
                case (Kind.I8, Kind.I4 or Kind.U4): Emit(Op.ConvI8I4, target, source); break;
                default:
                    EmitNarrow(width, target, source); // The low bytes of an I8 are where those of an I4 are.
                    break;
            }
            return true;
        }

        private void EmitNarrow(Kind kind, int to, int from) =>
            Emit(kind switch { Kind.I1 => Op.ConvI4I1, Kind.U1 => Op.ConvI4U1, Kind.I2 => Op.ConvI4I2, _ => Op.ConvI4U2 }, to, from);

        // ---- Control flow out of blocks --------------------------------------------------------------------------

        private void Return()
        {
            if (_method.ReturnType.Kind == Kind.Void)
            {
                Emit(Op.Ret);
                return;
            }
            int from = UseAs(Pop(), _method.ReturnType);
            if (_method.ReturnType.Kind == Kind.Struct)
                Emit(Op.RetMovN, from, _method.ReturnType.Size);
            else
                Emit(Is32(StackKind(_method.ReturnType.Kind)) ? Op.RetMov4 : Op.RetMov8, from);
        }

        /// <summary>The innermost clause whose handler has the offset.</summary>
        private int HandlerOf(int offset)
        {
            int best = -1;
            for (int i = 0; i < _clauses.Length; i++)
                if (offset >= _clauses[i].HandlerStart && offset < _clauses[i].HandlerEnd &&
                    (best < 0 || _clauses[i].HandlerEnd - _clauses[i].HandlerStart < _clauses[best].HandlerEnd - _clauses[best].HandlerStart))
                    best = i;
            return best;
        }

        private void Leave(int target)
        {
            _stack.Clear();
            for (int i = 0; i < _clauses.Length; i++)
            {
                if (_clauses[i].Kind != ExceptionRegionKind.Finally || _offset < _clauses[i].TryStart || _offset >= _clauses[i].TryEnd ||
                    (target >= _clauses[i].TryStart && target < _clauses[i].TryEnd))
                    continue;
                Emit(Op.CallFinally);
                EmitTarget(_clauses[i].HandlerStart);
                _code.Add(_clauses[i].Slot);
            }
            EmitRegion(target);
            SaveLabel(target);
            Emit(Op.Br);
            EmitTarget(target);
        }

        // ---- Calls -----------------------------------------------------------------------------------------------

        /// <summary>Puts the arguments of a call in consecutive slots, with the types that the method expects.</summary>
        private int PrepareArguments(InterpType[] parameters, bool hasThis)
        {
            int count = parameters.Length + (hasThis ? 1 : 0);
            int first = _stack.Count - count;
            int start = count == 0 ? Top : _stack[first].Offset;
            CopyAliases(first);
            for (int i = 0; i < count; i++)
            {
                int index = first + i;
                int parameter = hasThis ? i - 1 : i;
                if (parameter >= 0 && parameters[parameter].Kind != Kind.Struct)
                {
                    Entry entry = _stack[index];
                    int from = UseAs(entry, parameters[parameter]);
                    if (from != entry.Offset)
                        EmitMove(StackKind(parameters[parameter].Kind), parameters[parameter], entry.Offset, from);
                }
                else
                {
                    Materialize(index);
                }
            }
            _stack.RemoveRange(first, count);
            // Keep what is below in a slot too, since a call can change the locals it copies through a pointer.
            return start;
        }

        // A conversion changes a value in its slot, so the copies of it that are still to be made have to come first.
        private void CopyAliases(int first)
        {
            for (int i = first; i < _stack.Count; i++)
                if (_stack[i].Alias >= _stack[first].Offset)
                    Materialize(i);
        }

        private void PushResult(InterpType type)
        {
            if (type.Kind != Kind.Void)
                Push(type);
            else
                _frameSize = Math.Max(_frameSize, Top + 8);
            _lastResult = -1;
        }

        private void Call(object method, bool isVirtual)
        {
            InterpType constrained = _constrained;
            _constrained = null;

            if (method is ArrayMethod arrayMethod)
            {
                CallArray(arrayMethod);
                return;
            }
            if (method is AsyncCall async)
            {
                InterpType[] references = new InterpType[async.ArgumentCount];
                Array.Fill(references, InterpType.FromHost(typeof(nint)));
                Emit(Op.CallAsync, PrepareArguments(references, true), Data(async));
                PushResult(InterpType.FromHost(typeof(void)));
                return;
            }
            if (method is HostMethod host)
            {
                if (constrained == null && Intrinsic(host))
                    return;
                CallHost(host, isVirtual, constrained);
                return;
            }

            InterpMethod target = (InterpMethod)method;
            if (target.Name == "Invoke" && target.Owner.IsDelegate)
            {
                CallDelegate(target, target.Parameters, target.ReturnType);
                return;
            }
            bool isDirect = !isVirtual || !target.IsVirtual;
            if (constrained != null)
            {
                int self = _stack.Count - 1 - target.Parameters.Length;
                if (!constrained.IsValueType)
                {
                    LoadSelf(self);
                }
                else if (constrained.IsInterpreted)
                {
                    constrained.Load();
                    target = constrained.FindOverride(target) ?? target;
                    isDirect = target.Owner == constrained;
                    if (!isDirect)
                        BoxSelf(self, constrained);
                }
                else
                {
                    BoxSelf(self, constrained);
                }
            }
            if (isDirect && TryInline(target, isVirtual))
                return;
            int args = PrepareArguments(target.Parameters, !target.IsStatic);
            if (target.IsStatic)
                EmitInitClass(target.Owner);
            if (isDirect && isVirtual)
                Emit(Op.LdFldA, Top, args, 0); // A null check.
            if (isDirect)
                Emit(Op.Call, args, Data(target), target.Native->Id);
            else
                Emit(Op.CallVirt, args, Data(target), target.Native->Id);
            PushResult(target.ReturnType);
        }

        private void LoadSelf(int index)
        {
            Materialize(index);
            int slot = _stack[index].Offset;
            Emit(s_is32Bit ? Op.LdFld4 : Op.LdFld8, slot, slot, 0);
        }

        private void BoxSelf(int index, InterpType type)
        {
            Materialize(index);
            int slot = _stack[index].Offset;
            int temp = Top;
            _frameSize = Math.Max(_frameSize, temp + Align8(type.Size));
            switch (type.Kind)
            {
                case Kind.Struct: Emit(Op.LdFldN, temp, slot, 0, type.Size); break;
                case Kind.I1 or Kind.U1: Emit(Op.LdFldU1, temp, slot, 0); break;
                case Kind.I2 or Kind.U2: Emit(Op.LdFldU2, temp, slot, 0); break;
                default: Emit(Is32(StackKind(type.Kind)) ? Op.LdFld4 : Op.LdFld8, temp, slot, 0); break;
            }
            EmitBox(slot, temp, type);
        }

        private void CallDelegate(object invoke, InterpType[] parameters, InterpType returnType)
        {
            int args = PrepareArguments(parameters, true);
            _frameSize = Math.Max(_frameSize, 2 * Top - args + 32 + Align8(returnType.Size)); // Room for a copy of the arguments.
            Emit(Op.CallDelegate, args, Data(invoke));
            PushResult(returnType);
        }

        private void CallHost(HostMethod method, bool isVirtual, InterpType constrained)
        {
            if (!method.IsCallable)
                throw new MissingMethodException($"The code of '{method}' is not in the app. Keep it from being trimmed to use it from a loaded assembly.");
            if (method.Owner.Kind == Kind.Ref && method.Method.Name == "Invoke" && typeof(Delegate).IsAssignableFrom(method.Owner.Host))
            {
                CallDelegate(method, method.Parameters, method.ReturnType);
                return;
            }

            bool dispatch = isVirtual && method.IsVirtual && !method.Method.IsFinal && method.Owner.Host?.IsSealed != true;
            if (constrained != null)
            {
                int self = _stack.Count - 1 - method.Parameters.Length;
                if (!constrained.IsValueType)
                {
                    LoadSelf(self);
                }
                else
                {
                    if (constrained.IsInterpreted)
                    {
                        constrained.Load();
                        if (constrained.FindOverride(method) is InterpMethod target)
                        {
                            int direct = PrepareArguments(target.Parameters, true);
                            Emit(Op.Call, direct, Data(target), target.Native->Id);
                            PushResult(target.ReturnType);
                            return;
                        }
                    }
                    if (!constrained.IsInterpreted && FindUnboxedCode(constrained, method) is nint code and not 0)
                    {
                        int unboxed = PrepareArguments(method.Parameters, true);
                        Emit(Op.LdFldA, unboxed, unboxed, -IntPtr.Size);
                        _isLeaf = false;
                        Emit(Op.CallDirect, unboxed, Data(method), method.CallInfo, (int)code, (int)((long)code >> 32));
                        PushResult(method.ReturnType);
                        return;
                    }
                    int args = PrepareArguments(method.Parameters, true);
                    Emit(Op.CallHostConstrained, args, Data(method), Data(constrained));
                    PushResult(method.ReturnType);
                    return;
                }
            }
            int start = PrepareArguments(method.Parameters, !method.IsStatic);
            if (dispatch)
                Emit(Op.CallHostVirt, start, Data(method), method.Key);
            else
                EmitCallHost(start, method);
            PushResult(method.ReturnType);
        }

        /// <summary>
        /// Finds the code that a virtual or interface call runs for a compiled value type, if that needs no box. Such
        /// code expects one, but only skips its header. Zero if the method is not the type's own.
        /// </summary>
        private static nint FindUnboxedCode(InterpType type, HostMethod declared)
        {
            if (declared.DirectShape < 0 || declared.Resolver == 0 || declared.Method.IsGenericMethod || type.IsEnum || type.IsNullable || Array.Exists(type.Args, a => a.ContainsReferences) ||
                (declared.Owner.IsInterface && !declared.Method.IsAbstract))
                return 0;
            try
            {
                nint code = RuntimeAccess.ResolveVirtualOfType(declared, type.MethodTable);
                // What a struct inherits does look at the header.
                return declared.Owner.IsInterface || code != RuntimeAccess.ResolveVirtualOfType(declared, typeof(ValueType).TypeHandle.Value) ? code : 0;
            }
            catch (Exception e) when (e is NotSupportedException or EntryPointNotFoundException)
            {
                return 0;
            }
        }

        private void EmitCallHost(int args, HostMethod method)
        {
            if (method.DirectShape < 0 || (method.Owner.IsValueType && !method.IsStatic))
            {
                Emit(Op.CallHost, args, Data(method));
                return;
            }
            _isLeaf = false;
            Emit(Op.CallDirect, args, Data(method), method.CallInfo, (int)method.Code, (int)((long)method.Code >> 32));
        }

        private void CallArray(ArrayMethod method)
        {
            int rank = -method.Type.Rank;
            InterpType element = method.Type.Element, int32 = InterpType.FromHost(typeof(int));
            InterpType[] parameters = new InterpType[method.Name == "Set" ? rank + 1 : rank];
            Array.Fill(parameters, int32, 0, rank);
            if (method.Name == "Set")
                parameters[rank] = element;
            int args = PrepareArguments(parameters, true);
            Emit(Op.ArrayCall, args, Data(method), rank);
            PushResult(method.Name == "Set" ? InterpType.FromHost(typeof(void)) : method.Name == "Get" ? element : element.MakeByRef());
        }

        private void EmitNewObject(int to, InterpType type, nint table)
        {
            // The fast loop allocates the object itself, unless it has a finalizer or needs to be aligned.
            const uint HasFinalizer = 0x00100000, RequiresAlign8 = 0x1000;
            uint flags = *(uint*)table;
            bool isPlain = (flags & HasFinalizer) == 0 && (!s_is32Bit || (flags & RequiresAlign8) == 0);
            Emit(Op.NewObject, to, Data(type), (int)table, (int)((long)table >> 32), isPlain ? ((int*)table)[1] : 0);
        }

        private void EmitBox(int to, int from, InterpType type)
        {
            nint table = type.IsNullable ? 0 : type.MethodTable;
            bool isPlain = table != 0 && (!s_is32Bit || (*(uint*)table & 0x1000) == 0);
            Emit(Op.Box, to, from, Data(type), (int)table, (int)((long)table >> 32), isPlain ? ((int*)table)[1] : 0, type.Size);
        }

        private void EmitUnboxAny(int to, int from, InterpType type)
        {
            nint table = type.IsValueType && !type.IsNullable ? type.MethodTable : 0;
            Emit(Op.UnboxAny, to, from, Data(type), (int)table, (int)((long)table >> 32), (int)type.Kind, table == 0 ? 0 : type.Size);
        }

        private void EmitNewArray(int to, InterpType type, int length)
        {
            nint table = type.MethodTable;
            if (s_is32Bit && type.Element.Align == 8)
                table = 0;
            Emit(Op.NewArray, to, Data(type), length, (int)table, (int)((long)table >> 32));
        }

        /// <summary>The exact type that the fast loop can look for, or zero if only the slow path knows.</summary>
        private void EmitCast(Op op, int to, int from, InterpType type)
        {
            nint table = type.Kind == Kind.Ref && !type.IsInterface && !type.IsGenericParameter ? type.MethodTable : 0;
            Emit(op, to, from, Data(type), (int)table, (int)((long)table >> 32));
        }

        // ---- Inlining --------------------------------------------------------------------------------------------

        /// <summary>Whether the method is short and runs from its first instruction to its last one.</summary>
        private bool CanInline(InterpMethod target, out byte[] il, out MethodBodyBlock body)
        {
            const int MaxDepth = 4, MaxSize = 40;
            il = null;
            body = null;
            MethodDefinition definition = target.Assembly.Reader.GetMethodDefinition(target.Handle);
            if (_inlineDepth >= MaxDepth || target.IsAbstract || definition.RelativeVirtualAddress == 0 ||
                (definition.ImplAttributes & (MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization | MethodImplAttributes.Synchronized)) != 0)
                return false;
            body = target.Assembly.Image.GetMethodBody(definition.RelativeVirtualAddress);
            if (body.ExceptionRegions.Length != 0 || body.Size > MaxSize + 16)
                return false;
            il = body.GetILBytes();
            if (il.Length > MaxSize)
                return false;
            fixed (byte* p = il)
            {
                BlobReader reader = new BlobReader(p, il.Length);
                while (reader.RemainingBytes > 0)
                {
                    ILOpCode op = ReadOpCode(ref reader);
                    if (op == ILOpCode.Ret)
                        return reader.RemainingBytes == 0;
                    if (op.IsBranch() || op is ILOpCode.Switch or ILOpCode.Starg or ILOpCode.Starg_s or ILOpCode.Localloc or ILOpCode.Throw or
                        ILOpCode.Rethrow or ILOpCode.Jmp or ILOpCode.Endfinally or ILOpCode.Endfilter)
                        return false;
                    reader.Offset += OperandSize(op);
                }
            }
            return false;
        }

        private bool TryInlineConstructor(InterpMethod constructor, InterpType type, int start, int self)
        {
            if (!CanInline(constructor, out _, out _))
                return false;
            // The stack: the new object, "this", the arguments.
            int count = _stack.Count;
            _stack.Add(new Entry { Kind = Kind.Ref, Type = type, Offset = start, Alias = -1, AddressOf = -1 });
            _stack.Add(new Entry { Kind = Kind.Ref, Type = type, Offset = self, Alias = start, AddressOf = -1 });
            int offset = self + 8;
            foreach (InterpType parameter in constructor.Parameters)
            {
                _stack.Add(new Entry { Kind = StackKind(parameter.Kind), Type = parameter, Offset = offset, Alias = -1, AddressOf = -1 });
                offset += Align8(parameter.Size);
            }
            _lastResult = _lastStart = -1;
            if (TryInline(constructor, false))
                return true;
            _stack.RemoveRange(count, _stack.Count - count);
            return false;
        }

        /// <summary>Puts the instructions of a short method here instead of a call. Its arguments are on the stack.</summary>
        private bool TryInline(InterpMethod target, bool checkNull)
        {
            if (!Interpreter.s_optimize || !CanInline(target, out byte[] il, out MethodBodyBlock body))
                return false;

            // If something is missing that the method needs, it has to fail when it runs.
            Entry[] oldStack = _stack.ToArray();
            (int Code, int Fixups, int Data, int FrameSize, int LastResult, int LastStart, bool IsLeaf) old =
                (_code.Count, _fixups.Count, _data.Count, _frameSize, _lastResult, _lastStart, _isLeaf);
            int[] oldLast = _lastStart >= 0 ? [.. _code[_lastStart..]] : [];
            var caller = (_current, _assembly, _context, _args, _argOffsets, _argAddressed, _locals, _localOffsets, _localAddressed, _clauses, _isTarget, _offset, _inlineArgs, _next);
            bool succeeded = false;
            try
            {
                InlineBody(target, checkNull, il, body);
                succeeded = true;
            }
            catch (Exception e) when (e is NotSupportedException or MissingMemberException or TypeLoadException or BadImageFormatException)
            {
            }
            (_current, _assembly, _context, _args, _argOffsets, _argAddressed, _locals, _localOffsets, _localAddressed, _clauses, _isTarget, _offset, _inlineArgs, _next) = caller;
            if (succeeded)
                return true;
            _stack.Clear();
            _stack.AddRange(oldStack);
            _constrained = null;
            int from = old.LastStart >= 0 ? old.LastStart : old.Code;
            _code.RemoveRange(from, _code.Count - from);
            _code.AddRange(oldLast);
            _fixups.RemoveRange(old.Fixups, _fixups.Count - old.Fixups);
            _data.RemoveRange(old.Data, _data.Count - old.Data);
            (_frameSize, _lastResult, _lastStart, _isLeaf) = (old.FrameSize, old.LastResult, old.LastStart, old.IsLeaf);
            _addStart = -1;
            return false;
        }

        private void InlineBody(InterpMethod target, bool checkNull, byte[] il, MethodBodyBlock body)
        {
            List<InterpType> args = new();
            if (!target.IsStatic)
                args.Add(target.Owner.IsValueType ? target.Owner.MakeByRef() : target.Owner);
            args.AddRange(target.Parameters);
            int first = _stack.Count - args.Count, start = args.Count == 0 ? Top : _stack[first].Offset;
            InterpType[] locals = body.LocalSignature.IsNil ? Array.Empty<InterpType>()
                : [.. target.Assembly.Reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(target.Assembly.Signatures, target.Context)];

            if (target.IsStatic)
                EmitInitClass(target.Owner);
            (_current, _assembly, _context, _args, _locals, _clauses) = (target, target.Assembly, target.Context, args.ToArray(), locals, Array.Empty<Clause>());
            FindTargets(il);

            CopyAliases(first);

            // The arguments stay on the stack while the method runs, as its locals. They get the types that it expects.
            _argOffsets = new int[_args.Length];
            for (int i = 0; i < _args.Length; i++)
            {
                Entry entry = _stack[first + i];
                InterpType type = _args[i];
                _argOffsets[i] = entry.Offset;
                bool isThis = i == 0 && !target.IsStatic;
                bool isConst = (entry.IsConst && Is32(StackKind(type.Kind)) && type.Kind != Kind.R4 && (!IsSmall(type.Kind) || Fits(entry.Const, type.Kind))) || (entry.IsWide && StackKind(type.Kind) == entry.Kind);
                if (!isThis && type.Kind != Kind.Struct && !isConst && entry.AddressOf < 0 && UseAs(entry, type) == entry.Offset)
                {
                    entry.Alias = -1;
                    entry.IsConst = entry.IsWide = false;
                }
                if (type.Kind != Kind.Struct)
                    entry.Kind = StackKind(type.Kind);
                entry.Type = type;
                _stack[first + i] = entry;
                if (_argAddressed[i])
                    Materialize(first + i);
            }
            // A field access checks that itself.
            bool startsWithField = il.Length > 2 && il[0] == (byte)ILOpCode.Ldarg_0 && il[1] == (byte)ILOpCode.Ldfld;
            if (checkNull && !startsWithField)
            {
                int self = Use(_stack[first]);
                _frameSize = Math.Max(_frameSize, Top + 8);
                Emit(Op.LdFldA, Top, self, 0);
            }

            _localOffsets = new int[_locals.Length];
            for (int i = 0; i < _locals.Length; i++)
            {
                _localOffsets[i] = Push(_locals[i]);
                if (_locals[i].Kind == Kind.Struct)
                    Emit(Op.ZeroFrame, _localOffsets[i], Align8(_locals[i].Size));
                else
                    EmitLong(_localOffsets[i], 0);
            }
            _lastResult = _lastStart = -1;
            _inlineArgs = first;
            _inlineDepth++;
            try
            {
                fixed (byte* p = il)
                {
                    BlobReader reader = new BlobReader(p, il.Length);
                    while (reader.RemainingBytes > 1)
                    {
                        _offset = reader.Offset;
                        Instruction(ref reader, true);
                    }
                }
            }
            finally
            {
                _inlineDepth--;
            }

            InterpType returnType = target.ReturnType;
            if (returnType.Kind == Kind.Void)
            {
                _stack.RemoveRange(first, _stack.Count - first);
                _lastResult = _lastStart = -1;
                return;
            }
            // The result goes where the first argument was, unless it is a copy of something that stays.
            Entry result = Pop();
            int count = _code.Count, last = _lastResult, lastStart = _lastStart;
            int from = returnType.Kind == Kind.Struct || result.IsWide || result.AddressOf >= 0 ? Use(result) : UseAs(result, returnType);
            if (_code.Count != count)
                (last, lastStart) = (_lastResult, _lastStart);
            _stack.RemoveRange(first, _stack.Count - first);
            int to = Push(returnType);
            if (from >= start && from != to)
            {
                if (from == result.Offset && last >= 0 && last < _code.Count && _code[last] == from && returnType.Kind != Kind.Struct)
                {
                    _code[last] = to;
                    (_lastResult, _lastStart) = (last, lastStart);
                }
                else
                {
                    EmitMove(StackKind(returnType.Kind), returnType, to, from);
                }
            }
            else if (from != to)
            {
                Pop();
                result = new Entry { Kind = StackKind(returnType.Kind), Type = returnType, Offset = to, Alias = from, AddressOf = -1 };
                _stack.Add(result);
            }
        }

        private void NewObject(object constructor)
        {
            if (constructor is ArrayMethod array)
            {
                InterpType[] lengths = new InterpType[-array.Type.Rank];
                Array.Fill(lengths, InterpType.FromHost(typeof(int)));
                int lengthArgs = PrepareArguments(lengths, false);
                Emit(Op.ArrayCall, lengthArgs, Data(array), lengths.Length);
                PushResult(array.Type);
                return;
            }

            if (constructor is DelegateConstructor { Type: InterpType delegateType })
            {
                // The instruction before this one was "ldftn" or "ldvirtftn".
                object function = Pop().Token ?? throw new NotSupportedException("A delegate from a function pointer is not supported.");
                int target = Materialized(Pop());
                Emit(Op.NewDelegate, target, Data(delegateType), Data(function));
                Push(delegateType);
                _lastResult = -1;
                return;
            }

            HostMethod host = constructor as HostMethod;
            InterpMethod interpreted = constructor as InterpMethod;
            InterpType type = host?.Owner ?? interpreted.Owner;
            InterpType[] parameters = host?.Parameters ?? interpreted.Parameters;

            if (type.Host == typeof(string))
            {
                int stringArgs = PrepareArguments(parameters, false);
                Emit(Op.NewString, stringArgs, Data(host));
                PushResult(type);
                return;
            }
            if (host != null && !host.IsCallable)
                throw new MissingMethodException($"The code of '{host}' is not in the app. Keep it from being trimmed to use it from a loaded assembly.");

            // The result goes where the first argument is. "this" and the arguments go after it.
            int start = PrepareArguments(parameters, false);
            int argSize = 0;
            foreach (InterpType parameter in parameters)
                argSize += Align8(parameter.Size);
            int self = start + (type.IsValueType ? Align8(type.Size) : 8);
            _frameSize = Math.Max(_frameSize, self + 8 + argSize + 8);
            if (argSize != 0)
                Emit(Op.MovN, self + 8, start, argSize);
            EmitInitClass(type);
            if (type.IsValueType)
            {
                Emit(Op.ZeroFrame, start, Align8(type.Size));
                Emit(Op.LdFrameA, self, start);
            }
            else
            {
                nint table = type.MethodTable;
                EmitNewObject(start, type, table);
                if (interpreted == null || !TryInlineConstructor(interpreted, type, start, self))
                    EmitMove(Kind.Ref, null, self, start);
                else
                    return;
            }
            if (host != null)
                EmitCallHost(self, host);
            else
                Emit(Op.Call, self, Data(interpreted), interpreted.Native->Id);
            PushResult(type);
        }

        /// <summary>Calls that are instructions here, for speed or because compiled code treats them in a special way.</summary>
        private bool Intrinsic(HostMethod method)
        {
            Type owner = method.Owner.GenericDefinition?.Host ?? method.Owner.Host;
            string name = method.Method.Name;
            if (owner == typeof(Type) && name == nameof(Type.GetTypeFromHandle) && _stack[^1].Token is InterpType type)
            {
                Pop();
                Emit(Op.LdData, Push(Kind.Ref, InterpType.FromHost(typeof(Type))), Data(type.RuntimeType));
                return true;
            }
            if (owner == typeof(RuntimeHelpers))
            {
                if (name == nameof(RuntimeHelpers.InitializeArray) && _stack[^1].Token is InterpField data)
                {
                    Pop();
                    Emit(Op.InitArray, Use(Pop()), Data(data));
                    return true;
                }
                if (name == nameof(RuntimeHelpers.CreateSpan) && _stack[^1].Token is InterpField span)
                {
                    Pop();
                    InterpType element = method.ReturnType.Args[0];
                    int to = Push(method.ReturnType);
                    EmitAddress(to, span.StaticAddress);
                    Emit(Op.Ldc4, to + IntPtr.Size, span.Type.Size / element.Size);
                    _lastResult = -1;
                    return true;
                }
                if (name == nameof(RuntimeHelpers.IsReferenceOrContainsReferences))
                {
                    PushConst(InterpType.FromHost(method.Method.GetGenericArguments()[0]).ContainsReferences ? 1 : 0);
                    return true;
                }
            }
            if (owner == typeof(string) && name == "get_Chars")
            {
                Entry index = Pop(), s = Pop();
                int from = Use(s), i = Use(index);
                Emit(Op.LdChar, Push(Kind.U2, InterpType.FromHost(typeof(char))), from, i);
                return true;
            }
            if (owner == typeof(string) && name == "get_Length" || owner == typeof(Array) && name == "get_Length")
            {
                int from = Use(Pop());
                Emit(Op.LdLen, Push(Kind.I4, null), from);
                return true;
            }
            if (owner == typeof(object) && name == ".ctor")
            {
                Pop();
                return true;
            }
            if (owner == typeof(Math) && name == nameof(Math.Sqrt))
            {
                int from = ToFloat(Pop(), Kind.R8);
                Emit(Op.SqrtR8, Push(Kind.R8, null), from);
                return true;
            }
            return false;
        }
    }
}
