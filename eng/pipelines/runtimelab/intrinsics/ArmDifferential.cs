// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using ILCompiler;

internal static unsafe partial class Differential
{
    private static string ArmType(Type t) =>
        t.IsPointer ? "P" + ArmType(t.GetElementType()!) :
        !t.IsGenericType ? t.Name :
        (t.GenericTypeArguments.Length == 1 ? (t.GetGenericTypeDefinition() == typeof(Vector64<>) ? "V64" : "V128") : "T" + t.GenericTypeArguments.Length) + ArmType(t.GenericTypeArguments[0]);

    private static string ArmName(MethodInfo m) =>
        (m.DeclaringType!.IsNested ? m.DeclaringType.DeclaringType!.Name + "_Arm64" : m.DeclaringType.Name) + "_" + m.Name + string.Concat(m.GetParameters().Select(p => "_" + ArmType(p.ParameterType)));

    public static int RunArm(string[] args)
    {
        Type[] types = { typeof(Sve), typeof(Sve2), typeof(SveSha3), typeof(SveSm4),
            typeof(AdvSimd), typeof(Aes), typeof(Crc32), typeof(Dp), typeof(Rdm), typeof(Sha1), typeof(Sha256), typeof(Sha3), typeof(Sm4) };
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var methods = types.SelectMany(t => t.GetNestedTypes().Append(t)).SelectMany(t => t.GetMethods(flags)).Where(m => !m.IsSpecialName).OrderBy(ArmName, StringComparer.Ordinal);
        if (args.Length == 0)
        {
            foreach (MethodInfo m in methods)
            {
                int count = m.GetParameters().Length + (UsesFfr(m) ? 1 : 0);
                Console.WriteLine($"{ArmName(m)} {count} 0");
            }
            return 0;
        }
        if (!Sve.IsSupported || !Sve2.IsSupported || !SveSm4.IsSupported || !SveSha3.IsSupported || Vector<byte>.Count != 16)
            throw new PlatformNotSupportedException("Requires SVE2, SVE SHA3, SVE SM4 and VL=128");

        nint library = NativeLibrary.Load(args[0]);
        byte* data = (byte*)NativeMemory.AlignedAlloc(BufferBytes, 64);
        int checks = 0, errors = 0, tested = 0;
        var simdRandom = new Random(13);
        var sveRandom = new Random(13);
        foreach (MethodInfo method in methods)
        {
            string name = ArmName(method);
            bool sve = name.StartsWith("Sve", StringComparison.Ordinal);
            Random random = sve ? sveRandom : simdRandom;
            var native = NativeLibrary.GetExport(library, name);
            var pars = method.GetParameters();
            var readers = pars.Select(p => p.ParameterType.IsPointer ? null : s_read.MakeGenericMethod(p.ParameterType)).ToArray();
            var writer = method.ReturnType == typeof(void) ? null : s_write.MakeGenericMethod(method.ReturnType);
            object?[] values = new object?[pars.Length];
            bool indexed = method.Name.StartsWith("Gather") || method.Name.StartsWith("Scatter");
            bool pointers = pars.Any(p => p.ParameterType.IsPointer);
            Span<byte> all = new(data, BufferBytes);
            var memory = all.Slice(MemoryOffset, MemoryBytes);
            var reference = all.Slice(MemoryOffset + MemoryBytes, MemoryBytes);
            var actual = all.Slice(320, 64);
            var expected = all.Slice(384, 64);
            byte* address = data + MemoryOffset + MemoryBytes / 2;
            // Enumerate the Cartesian product for operations taking multiple
            // immediates, including all 16 scale factors and 32 mask patterns.
            var bounds = pars.Select((_, k) => sve ? LlvmIntrinsicILProvider.SveBounds(name, k) :
                LlvmIntrinsicILProvider.AdvSimdBounds(name, k)).ToArray();
            if (!sve && method.Name == "DotProductBySelectedQuadruplet")
                bounds[3] = (0, pars[2].ParameterType.GetGenericTypeDefinition() == typeof(Vector64<>) ? 1 : 3);
            if (name.StartsWith("Rdm_") && pars.Length == 4)
                bounds[3] = (0, (pars[2].ParameterType.GetGenericTypeDefinition() == typeof(Vector64<>) ? 8 : 16) /
                    (pars[2].ParameterType.GenericTypeArguments[0] == typeof(short) ? 2 : 4) - 1);
            if (!sve && method.Name == "XorRotateRight")
                bounds[^1] = (0, 63);
            int combinations = 1;
            foreach (var (lo, hi) in bounds)
            {
                if (hi - lo < 255)
                    combinations *= hi - lo + 1;
            }
            int iterations = Math.Max(Iterations, combinations);
            tested++;
            int failures = 0;
            for (int j = 0; j < iterations; j++)
            {
                random.NextBytes(all);
                if (j < 2) all[..320].Fill((byte)(j * 255));
                actual.Fill(0xCD);
                expected.Fill(0xCD);
                memory.CopyTo(reference);
                int control = j;
                for (int k = 0; k < pars.Length; k++)
                {
                    var t = pars[k].ParameterType;
                    byte* slot = data + k * SlotBytes;
                    if (t.IsPointer)
                    {
                        *(byte**)slot = address;
                        values[k] = Pointer.Box(address + MemoryBytes, t);
                        continue;
                    }
                    var (lo, hi) = bounds[k];
                    if (hi - lo < 255)
                    {
                        *slot = (byte)(lo + control % (hi - lo + 1));
                        control /= hi - lo + 1;
                    }
                    else if (t == typeof(byte))
                    {
                        *slot = (byte)j;
                    }
                    if (indexed && k == 1 && !pointers)
                    {
                        for (int lane = 0; lane < 2; lane++)
                            ((byte**)slot)[lane] = address + MemoryBytes + lane * 16;
                    }
                    if (indexed && k == 2 && pointers)
                    {
                        int bytes = (int)s_sizeOf.MakeGenericMethod(t.GenericTypeArguments[0]).Invoke(null, null)!;
                        for (int lane = 0; lane < 16 / bytes; lane++)
                        {
                            new Span<byte>(slot + lane * bytes, bytes).Clear();
                            slot[lane * bytes] = (byte)(lane * 8);
                        }
                    }
                    values[k] = readers[k]!.Invoke(null, new object[] { (nint)slot });
                    if (indexed && k == 1 && !pointers)
                        for (int lane = 0; lane < 2; lane++)
                            ((byte**)slot)[lane] -= MemoryBytes;
                }

                bool ffr = UsesFfr(method);
                var saved = new Span<byte>(data + pars.Length * SlotBytes, 16);
                if (ffr)
                    saved.Fill(255);
                Vector<byte> expectedFfr = Vector<byte>.AllBitsSet;
                try
                {
                    object? result;
                    if (method.Name.StartsWith("GetFfr"))
                    {
                        saved[(j % 17)..].Clear();
                        result = ReadFfr(method.Name, new Vector<byte>(saved));
                    }
                    else if (method.Name == "SetFfr")
                    {
                        expectedFfr = WriteFfr(values[0]!);
                        result = null;
                    }
                    else
                    {
                        result = method.Invoke(null, values);
                    }
                    writer?.Invoke(null, new object?[] { (nint)(data + 384), result });
                }
                catch (TargetInvocationException ex)
                {
                    if (failures++ == 0) Console.Error.WriteLine($"{name} {j} {ex.InnerException!.GetType()}");
                    errors++;
                    continue;
                }
                InvokeNative(native, pars.Length + (ffr ? 1 : 0), data + 320, data);
                checks++;
                if (!actual.SequenceEqual(expected) || !memory.SequenceEqual(reference) ||
                    (method.Name == "SetFfr" && new Vector<byte>(saved) != expectedFfr))
                {
                    if (failures++ == 0) Console.Error.WriteLine($"{name} {j} {Convert.ToHexString(actual)} {Convert.ToHexString(expected)} {memory.SequenceEqual(reference)}");
                    errors++;
                }
            }
        }
        NativeMemory.AlignedFree(data);
        NativeLibrary.Free(library);
        Console.WriteLine($"{tested} overloads, {checks} comparisons, {errors} failures");
        return errors == 0 ? 0 : 1;
    }

    // The JIT keeps logical FFR state per managed method. A reflection
    // invoke between SetFfr and GetFfr would observe another frame.
    private static object ReadFfr(string name, Vector<byte> mask)
    {
        Sve.SetFfr(mask);
        return name switch
        {
            nameof(Sve.GetFfrByte) => Sve.GetFfrByte(),
            nameof(Sve.GetFfrDouble) => Sve.GetFfrDouble(),
            nameof(Sve.GetFfrInt16) => Sve.GetFfrInt16(),
            nameof(Sve.GetFfrInt32) => Sve.GetFfrInt32(),
            nameof(Sve.GetFfrInt64) => Sve.GetFfrInt64(),
            nameof(Sve.GetFfrSByte) => Sve.GetFfrSByte(),
            nameof(Sve.GetFfrSingle) => Sve.GetFfrSingle(),
            nameof(Sve.GetFfrUInt16) => Sve.GetFfrUInt16(),
            nameof(Sve.GetFfrUInt32) => Sve.GetFfrUInt32(),
            nameof(Sve.GetFfrUInt64) => Sve.GetFfrUInt64(),
            _ => throw new InvalidOperationException(name)
        };
    }

    private static Vector<byte> WriteFfr(object input)
    {
        switch (input)
        {
            case Vector<byte> v: Sve.SetFfr(v); break;
            case Vector<double> v: Sve.SetFfr(v); break;
            case Vector<short> v: Sve.SetFfr(v); break;
            case Vector<int> v: Sve.SetFfr(v); break;
            case Vector<long> v: Sve.SetFfr(v); break;
            case Vector<sbyte> v: Sve.SetFfr(v); break;
            case Vector<float> v: Sve.SetFfr(v); break;
            case Vector<ushort> v: Sve.SetFfr(v); break;
            case Vector<uint> v: Sve.SetFfr(v); break;
            case Vector<ulong> v: Sve.SetFfr(v); break;
            default: throw new InvalidOperationException();
        }
        return Sve.GetFfrByte();
    }

    private static bool UsesFfr(MethodInfo m) => m.Name.Contains("Ffr") || m.Name.Contains("FirstFaulting") || m.Name.Contains("NonFaulting");
}

internal static class ArmTest
{
    public static int Main(string[] args) => Differential.RunArm(args);
}
