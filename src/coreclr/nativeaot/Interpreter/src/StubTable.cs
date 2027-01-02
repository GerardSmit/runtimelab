// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;

namespace NativeAot.Interpreter
{
    /// <summary>
    /// The entry points from compiled to interpreted code.
    ///
    /// WebAssembly checks the signature of each indirect call and has no code generation, so every entry point has
    /// to be compiled with the app, with the signature of its callers. A stub only knows its signature ("shape") and
    /// its number. Which method it runs depends on its first argument: a stub in a vtable looks at the type of
    /// "this", and a stub of a delegate at the closure. So a shape needs as many stubs as the largest number of
    /// methods with that shape in one type.
    ///
    /// The compiler makes the stubs that plugins need: see "PluginRootProvider" in ILCompiler.
    /// </summary>
    internal static unsafe class StubTable
    {
        private static readonly Dictionary<(string, int), nint> s_stubs = new();

        /// <summary>
        /// The signature as the code generator sees it: the result (v if there is none), then the parameters. A
        /// struct is passed as its only field, or else by reference. Keep in sync with "PluginRootProvider.ShapeOf".
        /// </summary>
        public static string ShapeOf(InterpType returnType, ReadOnlySpan<InterpType> parameters)
        {
            string shape = returnType.Kind == Kind.Void ? "v" : returnType.IsPassedByReference ? "v" + Pointer : LetterOf(returnType);
            foreach (InterpType parameter in parameters)
                shape += parameter.IsPassedByReference ? Pointer : LetterOf(parameter);
            return shape;
        }

        private static string Pointer => IntPtr.Size == 4 ? "i" : "l";

        private static string LetterOf(InterpType type) => (type.Kind == Kind.Struct ? type.OnlyField : type).Kind switch
        {
            Kind.R4 => "f",
            Kind.R8 => "d",
            Kind.I8 or Kind.U8 => "l",
            Kind.I or Kind.U or Kind.Ref or Kind.ByRef => Pointer,
            _ => "i",
        };

        public static nint Find(InterpMethod method, int index, int skip = 0)
        {
            string shape = ShapeOf(method.ReturnType, method.Parameters.AsSpan(skip));
            lock (s_stubs)
            {
                if (!s_stubs.TryGetValue((shape, index), out nint stub))
                {
                    stub = Create(shape, index);
                    if (stub == 0)
                        throw new NotSupportedException($"The app has no stub {index} for the signature '{shape}', which '{method}' needs to be called by compiled code. Was the app built for this plugin?");
                    s_stubs.Add((shape, index), stub);
                }
                return stub;
            }
        }

        private static nint Create(string shape, int index)
        {
            bool isVoid = shape[0] == 'v';
            Type[] args = new Type[isVoid ? shape.Length : shape.Length + 1];
            args[0] = typeof(FirstStub);
            for (int i = 1; i < args.Length; i++)
            {
                args[i] = shape[isVoid ? i : i - 1] switch
                {
                    'i' => typeof(int),
                    'l' => typeof(long),
                    'f' => typeof(float),
                    _ => typeof(double),
                };
            }
            try
            {
                for (; index > 0; index--)
                    args[0] = typeof(NextStub<>).MakeGenericType(args[0]);
                Type stub = typeof(StubTable).Assembly.GetType($"NativeAot.Interpreter.{(isVoid ? "VoidEntryStub" : "EntryStub")}`{args.Length}")?.MakeGenericType(args);
                return stub?.GetMethod("GetAddress", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null) is nint address ? address : 0;
            }
            catch (NotSupportedException)
            {
                return 0; // The compiler did not make it.
            }
        }

        /// <summary>An entry point that nothing calls.</summary>
        public static nint Any { get; } = (nint)(delegate*<void>)&NotCalled;

        private static void NotCalled() => throw new NotSupportedException();

        /// <summary>Gets a stub that the type does not use yet, and lets it run the method.</summary>
        public static nint Allocate(InterpType type, InterpMethod method)
        {
            foreach ((nint stub, InterpMethod used) in type.Stubs)
            {
                // An override of a method that has a stub already.
                if (used.Slot == method.Slot && used.Slot >= 0)
                {
                    type.Stubs[stub] = method;
                    return stub;
                }
            }
            for (int i = 0; ; i++)
            {
                nint stub = Find(method, i);
                if (type.Stubs.TryAdd(stub, method))
                    return stub;
            }
        }
    }
}
