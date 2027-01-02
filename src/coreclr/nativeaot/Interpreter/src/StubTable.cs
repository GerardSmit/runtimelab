// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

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
    /// </summary>
    internal static unsafe class StubTable
    {
        private static readonly Dictionary<string, nint[]> s_stubs = new();

        /// <summary>Adds stubs for a shape: the result, then the parameters without "this".</summary>
        public static void Add(string shape, params nint[] stubs)
        {
            lock (s_stubs)
                s_stubs[shape] = s_stubs.TryGetValue(shape, out nint[] existing) ? [.. existing, .. stubs] : stubs;
        }

        private static string ShapeOf(InterpType returnType, InterpType[] parameters)
        {
            string shape = ShapeOf(returnType) + ":";
            foreach (InterpType parameter in parameters)
                shape += ShapeOf(parameter);
            return shape;
        }

        private static string ShapeOf(InterpType type) => type.Kind switch
        {
            Kind.Void => "v",
            Kind.R4 => "f",
            Kind.R8 => "d",
            Kind.I8 or Kind.U8 => "l",
            Kind.Struct => "{" + type.FullName + "}",
            Kind.I or Kind.U or Kind.Ref or Kind.ByRef => IntPtr.Size == 4 ? "i" : "l",
            _ => "i",
        };

        public static nint Find(InterpMethod method, int index)
        {
            string shape = ShapeOf(method.ReturnType, method.Parameters);
            lock (s_stubs)
            {
                if (s_stubs.TryGetValue(shape, out nint[] stubs) && index < stubs.Length)
                    return stubs[index];
            }
            throw new NotSupportedException($"The app has no stub {index} with the shape '{shape}', which '{method}' needs to be called by compiled code.");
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
