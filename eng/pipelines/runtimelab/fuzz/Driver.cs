// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Runs the generated programs of one batch and prints one line per program:
//   <index> <seed> <checksum calls> <checksum> [<exception type>]
// Arguments: [first program index] [--sites]. With --sites, every checksum site is printed as
// "site <id> <value>" before the program's line, to find where two compilers first disagree.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Fuzzlyn.ExecutionServer
{
    // The interface the programs of the generator are written against.
    public interface IRuntime
    {
        void Checksum<T>(string id, T val) where T : unmanaged;
        void ChecksumSingle(string id, float val);
        void ChecksumDouble(string id, double val);
        void ChecksumSingles<T>(string id, T val) where T : unmanaged;
        void ChecksumDoubles<T>(string id, T val) where T : unmanaged;
    }

    // An FNV-1a hash of the checksummed values. NaN payloads are not compared: they differ between
    // instruction sequences that are equally correct.
    public sealed unsafe class Runtime : IRuntime
    {
        private ulong _state = 14695981039346656037;
        private readonly bool _printSites;

        public Runtime(bool printSites) => _printSites = printSites;

        public long Calls { get; private set; }
        public string Hash => _state.ToString("X16");

        public void Checksum<T>(string id, T val) where T : unmanaged
        {
            Calls++;
            if (_printSites)
                Console.WriteLine($"site {id} {val}");
            Add(ref Unsafe.As<T, byte>(ref val), sizeof(T));
        }

        public void ChecksumSingle(string id, float val) => ChecksumSingles(id, val);
        public void ChecksumDouble(string id, double val) => ChecksumDoubles(id, val);

        public void ChecksumSingles<T>(string id, T val) where T : unmanaged
        {
            Calls++;
            ReadOnlySpan<float> values = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, float>(ref val), sizeof(T) / sizeof(float));
            foreach (float value in values)
            {
                float v = float.IsNaN(value) ? float.NaN : value;
                if (_printSites)
                    Console.WriteLine($"site {id} {BitConverter.SingleToUInt32Bits(v):X8}");
                Add(ref Unsafe.As<float, byte>(ref v), sizeof(float));
            }
        }

        public void ChecksumDoubles<T>(string id, T val) where T : unmanaged
        {
            Calls++;
            ReadOnlySpan<double> values = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T, double>(ref val), sizeof(T) / sizeof(double));
            foreach (double value in values)
            {
                double v = double.IsNaN(value) ? double.NaN : value;
                if (_printSites)
                    Console.WriteLine($"site {id} {BitConverter.DoubleToUInt64Bits(v):X16}");
                Add(ref Unsafe.As<double, byte>(ref v), sizeof(double));
            }
        }

        private void Add(ref byte data, int length)
        {
            for (int i = 0; i < length; i++)
            {
                _state ^= Unsafe.AddByteOffset(ref data, i);
                _state *= 1099511628211;
            }
        }
    }
}

public static class FuzzDriver
{
    public static int Main(string[] args)
    {
        int first = args.Length > 0 ? int.Parse(args[0]) : 0;
        bool printSites = Array.IndexOf(args, "--sites") >= 0;
        bool only = Array.IndexOf(args, "--only") >= 0;

        var programs = FuzzPrograms.All;
        for (int i = first; i < (only ? Math.Min(first + 1, programs.Length) : programs.Length); i++)
        {
            (string seed, Action<Fuzzlyn.ExecutionServer.IRuntime> main) = programs[i];
            var runtime = new Fuzzlyn.ExecutionServer.Runtime(printSites);
            string exception = "";
            try
            {
                main(runtime);
            }
            catch (Exception e)
            {
                exception = " " + e.GetType().FullName;
            }
            Console.WriteLine($"{i} {seed} {runtime.Calls} {runtime.Hash}{exception}");
        }
        Console.WriteLine("done");
        return 100;
    }
}
