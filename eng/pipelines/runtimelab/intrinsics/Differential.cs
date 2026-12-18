// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

internal static unsafe partial class Differential
{
    private const int SlotBytes = 64;
    private const int MemoryBytes = 512;
    private const int MemoryOffset = 8 * SlotBytes;
    private const int BufferBytes = MemoryOffset + 2 * MemoryBytes;
    private const int Iterations = 256;

    private static readonly Type[] s_families =
    {
        typeof(Bmi1), typeof(Bmi2), typeof(Sse), typeof(Sse2), typeof(Sse3),
        typeof(Ssse3), typeof(Sse41), typeof(Avx), typeof(Avx2), typeof(Fma),
        typeof(Avx512F), typeof(Avx512BW), typeof(Avx512CD), typeof(Avx512DQ), typeof(Avx512Vbmi), typeof(Avx512Vbmi2), typeof(Avx512Bmm),
    };

    private static readonly MethodInfo s_read = GetHelper(nameof(Read));
    private static readonly MethodInfo s_write = GetHelper(nameof(Write));
    private static readonly MethodInfo s_sizeOf = GetHelper(nameof(SizeOf));

    private static MethodInfo GetHelper(string name) =>
        typeof(Differential).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    private static object Read<T>(nint address) where T : unmanaged => Unsafe.ReadUnaligned<T>((void*)address);
    private static void Write<T>(nint address, object value) where T : unmanaged => Unsafe.WriteUnaligned((void*)address, (T)value);
    private static int SizeOf<T>() where T : unmanaged => Unsafe.SizeOf<T>();

    private static IEnumerable<MethodInfo> GetMethods()
    {
        const BindingFlags Flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;
        Type[] extensions = { typeof(Avx10v1), typeof(Avx10v2), typeof(Gfni), typeof(AvxVnni),
            typeof(AvxVnniInt8), typeof(AvxVnniInt16), typeof(Aes), typeof(Pclmulqdq) };
        foreach (Type family in s_families.Concat(extensions))
        {
            foreach (Type type in Types(family))
            {
                foreach (MethodInfo method in type.GetMethods(Flags))
                {
                    if (!method.IsSpecialName)
                        yield return method;
                }
            }
        }

        static IEnumerable<Type> Types(Type family) =>
            family.GetNestedTypes().SelectMany(Types).Prepend(family);
    }

    private static string EncodeType(Type type)
    {
        if (type.IsPointer)
            return "P" + EncodeType(type.GetElementType()!);
        if (type.IsGenericType)
        {
            string width = type.GetGenericTypeDefinition() == typeof(Vector128<>) ? "V128" :
                type.GetGenericTypeDefinition() == typeof(Vector256<>) ? "V256" : "V512";
            return width + type.GenericTypeArguments[0].Name;
        }
        return type.Name;
    }

    private static string EncodeName(MethodInfo method)
    {
        Type type = method.DeclaringType!;
        string prefix = type.FullName![(type.Namespace!.Length + 1)..].Replace('+', '_');
        return prefix + "_" + method.Name + string.Concat(method.GetParameters().Select(p => "_" + EncodeType(p.ParameterType)));
    }

    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            foreach (MethodInfo method in GetMethods())
            {
                int resultBytes = method.ReturnType == typeof(void)
                    ? 0
                    : (int)s_sizeOf.MakeGenericMethod(method.ReturnType).Invoke(null, null)!;
                Console.WriteLine($"{EncodeName(method)} {method.GetParameters().Length} {resultBytes}");
            }
            return 0;
        }

        if (!Fma.IsSupported || !Avx2.IsSupported || !Bmi1.X64.IsSupported || !Bmi2.X64.IsSupported)
        {
            Console.Error.WriteLine("The reference test requires .NET 11 x64 with AVX2, FMA, BMI1 and BMI2 enabled.");
            return 1;
        }

        nint library = NativeLibrary.Load(args[0]);
        byte* data = (byte*)NativeMemory.AlignedAlloc(BufferBytes, 64);
        if (data == null)
            throw new OutOfMemoryException();

        try
        {
            return CompareAll(library, data);
        }
        finally
        {
            NativeMemory.AlignedFree(data);
            NativeLibrary.Free(library);
        }
    }

    private static int CompareAll(nint library, byte* data)
    {
        Random random = new(13);
        int checks = 0;
        int failures = 0;
        int methods = 0;
        int total = 0;
        foreach (MethodInfo method in GetMethods())
        {
            total++;
            // BMM uses portable operations, so it can also run against a scalar reference.
            if (method.DeclaringType != typeof(Avx512Bmm) &&
                !(bool)method.DeclaringType!.GetProperty("IsSupported", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)!.GetValue(null)!)
                continue;
            string name = EncodeName(method);
            nint native = NativeLibrary.GetExport(library, name);
            failures += CompareMethod(method, name, native, data, random, ref checks);
            methods++;
        }

        Console.WriteLine($"{methods}/{total} overloads, {checks} comparisons, {failures} failures");
        if (methods != total && Environment.GetEnvironmentVariable("REQUIRE_ALL_INTRINSICS") == "1")
            return 1;
        return failures == 0 ? 0 : 1;
    }

    private static int CompareMethod(MethodInfo method, string name, nint native, byte* data, Random random, ref int checks)
    {
        ParameterInfo[] parameters = method.GetParameters();
        MethodInfo?[] readers = parameters.Select(p => p.ParameterType.IsPointer
            ? null
            : s_read.MakeGenericMethod(p.ParameterType)).ToArray();
        MethodInfo? writer = method.ReturnType == typeof(void) ? null : s_write.MakeGenericMethod(method.ReturnType);
        object?[] args = new object?[parameters.Length];
        bool gather = method.Name.StartsWith("Gather", StringComparison.Ordinal);
        Span<byte> all = new(data, BufferBytes);
        Span<byte> output = new(data + 5 * SlotBytes, SlotBytes);
        Span<byte> expected = new(data + 6 * SlotBytes, SlotBytes);
        Span<byte> memory = new(data + MemoryOffset, MemoryBytes);
        Span<byte> referenceMemory = new(data + MemoryOffset + MemoryBytes, MemoryBytes);
        byte* address = data + MemoryOffset + MemoryBytes / 2;
        byte* referenceAddress = address + MemoryBytes;
        int failures = 0;

        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            random.NextBytes(all);
            if (iteration < 2)
            {
                all.Slice(0, 5 * SlotBytes).Fill((byte)(iteration * 255));
            }
            output.Fill(0xCD);
            expected.Fill(0xCD);
            memory.CopyTo(referenceMemory);
            for (int index = 0; index < args.Length; index++)
            {
                ParameterInfo parameter = parameters[index];
                byte* slot = data + index * SlotBytes;
                if (parameter.ParameterType.IsPointer)
                {
                    args[index] = Pointer.Box(referenceAddress, parameter.ParameterType);
                    *(byte**)slot = address;
                }
                else
                {
                    PrepareArgument(parameter, slot, gather, iteration, random);
                    args[index] = readers[index]!.Invoke(null, new object[] { (nint)slot });
                }
            }

            try
            {
                if (method.DeclaringType == typeof(Avx512Bmm) && !Avx512Bmm.IsSupported)
                {
                    ReferenceBmm(method, data, expected);
                }
                else
                {
                    object? result = method.Invoke(null, args);
                    writer?.Invoke(null, new object?[] { (nint)(data + 6 * SlotBytes), result });
                }
            }
            catch (TargetInvocationException ex)
            {
                if (failures++ == 0)
                    Console.Error.WriteLine($"{name} iteration {iteration}: {ex.InnerException}");
                continue;
            }

            InvokeNative(native, parameters.Length, writer == null ? null : data + 5 * SlotBytes, data);
            Sse2.MemoryFence();
            checks++;
            bool outputMatches = output.SequenceEqual(expected) ||
                (method.DeclaringType == typeof(Fma) && EquivalentFmaNaNs(method, all, output, expected));
            bool memoryMatches = memory.SequenceEqual(referenceMemory);
            if ((!outputMatches || !memoryMatches) && failures++ == 0)
            {
                Console.Error.WriteLine($"{name} iteration {iteration}: " +
                    $"got {Convert.ToHexString(output)}, expected {Convert.ToHexString(expected)}, " +
                    $"memory matches: {memoryMatches}");
            }
        }

        return failures;
    }

    private static void ReferenceBmm(MethodInfo method, byte* data, Span<byte> expected)
    {
        int bytes = (int)s_sizeOf.MakeGenericMethod(method.ReturnType).Invoke(null, null)!;
        if (method.Name == "ReverseBits")
        {
            for (int i = 0; i < bytes; i++)
            {
                int reversed = 0;
                for (int bit = 0; bit < 8; bit++)
                    reversed |= ((data[i] >> bit) & 1) << (7 - bit);
                expected[i] = (byte)reversed;
            }
            return;
        }

        bool xor = method.Name.Contains("Xor", StringComparison.Ordinal);
        new ReadOnlySpan<byte>(data, bytes).CopyTo(expected);
        Span<ushort> output = MemoryMarshal.Cast<byte, ushort>(expected);
        ushort* left = (ushort*)(data + SlotBytes);
        ushort* right = (ushort*)(data + 2 * SlotBytes);
        for (int block = 0; block < bytes / 2; block += 16)
        {
            for (int row = 0; row < 16; row++)
            {
                for (int column = 0; column < 16; column++)
                {
                    for (int k = 0; k < 16; k++)
                    {
                        if (((left[block + row] >> k) & (right[block + k] >> column) & 1) != 0)
                        {
                            if (xor)
                                output[block + row] ^= (ushort)(1 << column);
                            else
                                output[block + row] |= (ushort)(1 << column);
                        }
                    }
                }
            }
        }
    }

    // LLVM can commute the multiplicands. If both are NaNs, either payload can
    // survive. Compare all other bits, including signed zeros and untouched lanes.
    private static bool EquivalentFmaNaNs(MethodInfo method, Span<byte> all, Span<byte> output, Span<byte> expected)
    {
        bool single = method.ReturnType.GetGenericArguments()[0] == typeof(float);
        int size = single ? 4 : 8;
        ulong quiet = single ? 0x00400000u : 0x0008000000000000ul;
        ulong infinity = single ? 0x7f800000u : 0x7ff0000000000000ul;
        ulong magnitude = single ? 0x7fffffffu : 0x7ffffffffffffffful;
        int length = method.Name.EndsWith("Scalar", StringComparison.Ordinal) ? size : (method.ReturnType.GetGenericTypeDefinition() == typeof(Vector128<>) ? 16 : 32);
        if (!output[length..].SequenceEqual(expected[length..]))
            return false;
        for (int i = 0; i < length; i += size)
        {
            ulong actual = ReadBits(output[i..]);
            ulong reference = ReadBits(expected[i..]);
            if (actual == reference)
                continue;
            ulong a = ReadBits(all[i..]);
            ulong b = ReadBits(all[(SlotBytes + i)..]);
            if ((a & magnitude) <= infinity || (b & magnitude) <= infinity ||
                !((actual == (a | quiet) && reference == (b | quiet)) ||
                  (actual == (b | quiet) && reference == (a | quiet))))
                return false;
        }
        return true;

        ulong ReadBits(Span<byte> bytes) => single ? BitConverter.ToUInt32(bytes) : BitConverter.ToUInt64(bytes);
    }

    private static void PrepareArgument(ParameterInfo parameter, byte* slot, bool gather, int iteration, Random random)
    {
        Type type = parameter.ParameterType;
        if (type == typeof(byte))
        {
            // Gather accepts only hardware scale factors. Other imm8 operands
            // cover all byte values, including the ignored high bits.
            *slot = gather ? (byte)(1 << (iteration % 4)) : (byte)iteration;
            if (parameter.Member.Name is "Range" or "RangeScalar" or "GetMantissa" or "GetMantissaScalar")
                *slot &= 15;
            if (parameter.Member.Name is "MinMax" or "MinMaxScalar")
                *slot &= 31;
        }
        else if (type == typeof(FloatRoundingMode))
        {
            *slot = (byte)(8 + iteration % 4);
        }
        else if (type == typeof(FloatComparisonMode))
        {
            *slot = (byte)(iteration % 32);
        }
        else if (gather && parameter.Name == "index")
        {
            // Give each lane a signed index within the allocation, even at scale 8.
            int width = type.GetGenericTypeDefinition() == typeof(Vector128<>) ? 16 : 32;
            if (type.GenericTypeArguments[0] == typeof(int))
            {
                for (int lane = 0; lane < width / sizeof(int); lane++)
                    ((int*)slot)[lane] = random.Next(-27, 28);
            }
            else
            {
                for (int lane = 0; lane < width / sizeof(long); lane++)
                    ((long*)slot)[lane] = random.Next(-27, 28);
            }
        }
    }

    private static void InvokeNative(nint native, int arity, byte* result, byte* data)
    {
        byte* a = data;
        byte* b = a + SlotBytes;
        byte* c = b + SlotBytes;
        byte* d = c + SlotBytes;
        byte* e = d + SlotBytes;
        switch (arity)
        {
            case 0:
                ((delegate* unmanaged<void*, void>)native)(result);
                break;
            case 1:
                ((delegate* unmanaged<void*, void*, void>)native)(result, a);
                break;
            case 2:
                ((delegate* unmanaged<void*, void*, void*, void>)native)(result, a, b);
                break;
            case 3:
                ((delegate* unmanaged<void*, void*, void*, void*, void>)native)(result, a, b, c);
                break;
            case 4:
                ((delegate* unmanaged<void*, void*, void*, void*, void*, void>)native)(result, a, b, c, d);
                break;
            case 5:
                ((delegate* unmanaged<void*, void*, void*, void*, void*, void*, void>)native)(result, a, b, c, d, e);
                break;
            default:
                throw new InvalidOperationException($"Unexpected intrinsic arity {arity}");
        }
    }
}
