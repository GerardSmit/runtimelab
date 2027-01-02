// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using Internal.JitInterface;
using Internal.TypeSystem;
using Xunit;

namespace ILCompiler.Compiler.Tests
{
    // Runs the LLVM code generators inside the JIT of the build machine.
    public class LlvmConsoleObjectTests
    {
        static LlvmConsoleObjectTests()
        {
            var target = new TargetDetails(TargetArchitecture.PowerPC, TargetOS.Linux, TargetAbi.NativeAot, llvmCodegen: true);
            JitConfigProvider.Initialize(target, [], []);
        }

        // The sum of a comparison and another value: on PowerPC, instruction selection tries to fold the sum into a select.
        private const string Ir = """
            define i32 @AddComparison(i32 %a, i32 %b, i32 %c) {
              %less = icmp slt i32 %a, %b
              %value = zext i1 %less to i32
              %sum = add i32 %value, %c
              ret i32 %sum
            }

            define i32 @XorComparison(i32 %a, i32 %b, i32 %c) {
              %less = icmp ult i32 %a, %b
              %value = sext i1 %less to i32
              %result = xor i32 %c, %value
              ret i32 %result
            }
            """;

        [Theory]
        [InlineData("powerpc-unknown-unknown-eabi", 20)]
        [InlineData("mipsel-unknown-unknown-elf", 8)]
        [InlineData("armv5te-unknown-none-eabi", 40)]
        [InlineData("armv4t-unknown-none-eabi", 40)]
        [InlineData("armv6k-unknown-none-eabihf", 40)]
        [InlineData("thumbv7-unknown-none-eabihf", 40)]
        public void CompileToAnObject(string triple, int elfMachine)
        {
            string layout = CorInfoImpl.JitGetDataLayout(triple, triple);
            string ir = $"target datalayout = \"{layout}\"\ntarget triple = \"{triple}\"\n{Ir}\0";
            string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".o");
            try
            {
                CorInfoImpl.JitWriteBitcode(path, Encoding.UTF8.GetBytes(ir), debugInfo: false);
                byte[] elf = File.ReadAllBytes(path);
                Assert.Equal("\u007fELF"u8.ToArray(), elf[..4]);
                bool bigEndian = elf[5] == 2;
                Assert.Equal(layout.StartsWith('E'), bigEndian);
                Assert.Equal(elfMachine, bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(elf.AsSpan(18)) : BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(18)));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
