// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.Interop.UnitTests;
using Xunit;

#pragma warning disable IL2026, IL2075 // The tests load the program they compiled.

namespace JSImportGenerator.Unit.Tests
{
    // NAOT-LLVM: the async entry point thunk of the NativeAOT-LLVM build integration, and the generator part
    // which feeds it.
    public class AsyncEntryPointTests
    {
        public static object[][] DeclarationSnippets =
        [
            ["partial struct", "public partial struct Program { private static void Main() { } }"],
            ["partial record", "public partial record Program { private static void Main() { } }"],
            ["partial record struct", "public partial record struct Program { private static void Main() { } }"],
            ["partial interface", "public partial interface Program { private static void Main() { } }"],
            ["partial class", "public partial class Program { private static void Main() { } }"],
            ["escaped class", "public partial class @class { private static void Main() { } }"],
            ["escaped struct", "public partial struct @struct { private static void Main(string[] args) { } }"],
            ["escaped namespace", "namespace @int { public partial class Program { private static void Main() { } } }"],
            ["escaped nested namespace", "namespace A.@event.@namespace { public partial class @record { private static int Main() => 0; } }"],
            ["escaped public class", "public class @class { public static void Main() { } }"],
            ["escaped public namespace", "namespace @int { public class Program { public static void Main() { } } }"],
            ["public struct", "public struct Program { public static void Main() { } }"],
        ];

        [Theory]
        [MemberData(nameof(DeclarationSnippets))]
        public void EntryPointDeclarationsCompile(string description, string source)
        {
            _ = description;
            Compilation comp = JSTestUtils.CreateEntryPointCompilation(source);
            TestUtils.AssertPreSourceGeneratorCompilation(comp);

            Compilation newComp = TestUtils.RunGenerators(comp, out var generatorDiags, new Microsoft.Interop.JavaScript.JSExportGenerator());
            Assert.Empty(generatorDiags);
            TestUtils.AssertPostSourceGeneratorCompilation(newComp);
        }

        private const string UnrelatedExportWithPrivateMain = """
            using System.Runtime.InteropServices.JavaScript;
            namespace Test
            {
                public static class Program
                {
                    private static void Main() { }

                    [JSExport]
                    public static int Square(int x) => x * x;
                }
            }
            """;

        [Fact]
        public void UnrelatedExportDoesNotEnableEntryPointHandling()
        {
            // Without the thunk class, nothing consumes the information about the entry point.
            Compilation comp = JSTestUtils.CreateEntryPointCompilation(UnrelatedExportWithPrivateMain, includeThunk: false);
            Compilation newComp = TestUtils.RunGenerators(comp, out var generatorDiags, new Microsoft.Interop.JavaScript.JSExportGenerator());
            Assert.Empty(generatorDiags);
            Assert.DoesNotContain(newComp.SyntaxTrees, t => t.ToString().Contains("GetEntryPointInfo"));
            TestUtils.AssertPostSourceGeneratorCompilation(newComp);
        }

        [Fact]
        public void EntryPointHandlingIsEnabledByTheThunk()
        {
            Compilation comp = JSTestUtils.CreateEntryPointCompilation(UnrelatedExportWithPrivateMain, includeThunk: true);
            TestUtils.RunGenerators(comp, out var generatorDiags, new Microsoft.Interop.JavaScript.JSExportGenerator());
            Diagnostic diagnostic = Assert.Single(generatorDiags);
            Assert.Contains("is not 'partial'", diagnostic.GetMessage());
        }

        // Compiles a program whose Main delegates to a static delegate, so that a test picks its behavior.
        private static Func<Delegate, Task<int>> CreateThunkInvoker(bool taskOfInt)
        {
            string source = taskOfInt
                ? """
                  using System;
                  using System.Threading.Tasks;
                  public static class Program
                  {
                      public static Func<Task<int>> Impl;
                      public static Task<int> Main() => Impl();
                  }
                  """
                : """
                  using System;
                  using System.Threading.Tasks;
                  public static class Program
                  {
                      public static Func<Task> Impl;
                      public static Task Main() => Impl();
                  }
                  """;

            Compilation comp = JSTestUtils.CreateEntryPointCompilation(source);
            Compilation newComp = TestUtils.RunGenerators(comp, out var generatorDiags, new Microsoft.Interop.JavaScript.JSExportGenerator());
            Assert.Empty(generatorDiags);

            using MemoryStream stream = new();
            var emitResult = newComp.Emit(stream);
            Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));

            Assembly assembly = Assembly.Load(stream.ToArray());
            FieldInfo impl = assembly.GetType("Program")!.GetField("Impl")!;
            MethodInfo thunk = assembly
                .GetType("System.Runtime.InteropServices.JavaScript.GeneratedAsyncEntryPointThunkClass")!
                .GetMethod("AsyncEntryPointThunk", BindingFlags.Static | BindingFlags.NonPublic)!;

            return implementation =>
            {
                impl.SetValue(null, implementation);
                return (Task<int>)thunk.Invoke(null, [(nint)0, Array.Empty<string>(), false])!;
            };
        }

        public static object[][] Signatures = [[false], [true]];

        private static Delegate Wrap(bool taskOfInt, Func<Task> implementation, int exitCode = 0) => taskOfInt
            ? new Func<Task<int>>(async () => { await implementation(); return exitCode; })
            : implementation;

        // The thunks must be driven by tasks which complete after the thunk returned, too.
        private static async Task<Task<int>> InvokeAndWaitForCompletion(Task<int> thunkTask)
        {
            await Task.WhenAny(thunkTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(thunkTask.IsCompleted, "The task of the entry point thunk did not complete.");
            return thunkTask;
        }

        [Theory]
        [MemberData(nameof(Signatures))]
        public async Task Success(bool taskOfInt)
        {
            var invoke = CreateThunkInvoker(taskOfInt);
            Task<int> task = await InvokeAndWaitForCompletion(invoke(Wrap(taskOfInt, () => Task.CompletedTask, exitCode: 7)));
            Assert.Equal(TaskStatus.RanToCompletion, task.Status);
            Assert.Equal(taskOfInt ? 7 : 0, task.Result);
        }

        [Theory]
        [MemberData(nameof(Signatures))]
        public async Task AlreadyCanceled(bool taskOfInt)
        {
            var invoke = CreateThunkInvoker(taskOfInt);
            Task<int> task = await InvokeAndWaitForCompletion(invoke(Wrap(taskOfInt, () => Task.FromCanceled(new CancellationToken(true)))));
            Assert.Equal(TaskStatus.Canceled, task.Status);
            Assert.Null(task.Exception);
        }

        [Theory]
        [MemberData(nameof(Signatures))]
        public async Task CanceledAfterAWhile(bool taskOfInt)
        {
            var invoke = CreateThunkInvoker(taskOfInt);
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> task = invoke(Wrap(taskOfInt, () => tcs.Task));
            Assert.False(task.IsCompleted);

            tcs.SetCanceled();
            task = await InvokeAndWaitForCompletion(task);
            Assert.Equal(TaskStatus.Canceled, task.Status);
        }

        [Theory]
        [MemberData(nameof(Signatures))]
        public async Task Exception(bool taskOfInt)
        {
            var invoke = CreateThunkInvoker(taskOfInt);
            Task<int> task = await InvokeAndWaitForCompletion(invoke(Wrap(taskOfInt, () => Task.FromException(new InvalidOperationException("boom")))));
            Assert.Equal(TaskStatus.Faulted, task.Status);
            // The host reports "Exception.InnerException", which has to be the exception of the entry point.
            Exception reported = task.Exception!.InnerException!;
            Assert.IsType<InvalidOperationException>(reported);
            Assert.Equal("boom", reported.Message);
        }

        [Theory]
        [MemberData(nameof(Signatures))]
        public async Task ExceptionAfterAWhile(bool taskOfInt)
        {
            var invoke = CreateThunkInvoker(taskOfInt);
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> task = invoke(Wrap(taskOfInt, () => tcs.Task));
            Assert.False(task.IsCompleted);

            tcs.SetException(new InvalidOperationException("late boom"));
            task = await InvokeAndWaitForCompletion(task);
            Assert.Equal(TaskStatus.Faulted, task.Status);
            Exception reported = task.Exception!.InnerException!;
            Assert.IsType<InvalidOperationException>(reported);
            Assert.Equal("late boom", reported.Message);
        }
    }
}
