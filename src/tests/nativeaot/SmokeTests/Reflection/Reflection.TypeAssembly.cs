// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;

// NAOT-LLVM: Type.Assembly is looked up once per defining scope. Types of one assembly, in any namespace, must
// get the same instance on every call, and types of other assemblies their own.
static class TestTypeAssembly
{
    public static void Run()
    {
        Console.WriteLine(nameof(TestTypeAssembly));

        Assembly executing = Assembly.GetExecutingAssembly();
        for (int i = 0; i < 3; i++)
        {
            Check(executing, typeof(TestTypeAssembly).Assembly);
            Check(executing, typeof(TypeAssemblyNamespace.Inner.TypeInNamespace).Assembly);
            Check(executing, typeof(TypeAssemblyNamespace.Inner.TypeInNamespace.Nested).Assembly);
            Check(executing, typeof(TypeAssemblyNamespace.Inner.TypeInNamespace).GetNestedType("Nested").Assembly);
            Check(executing, Type.GetType("TypeAssemblyNamespace.Inner.TypeInNamespace").Assembly);
        }

        Assembly coreLib = typeof(object).Assembly;
        Check(coreLib, typeof(string).Assembly);
        Check(coreLib, typeof(Dictionary<string, int>).Assembly);
        Check(coreLib, typeof(List<>).Assembly);
        Check(coreLib, typeof(System.Runtime.CompilerServices.Unsafe).Assembly);

        Assembly console = typeof(System.Console).Assembly;
        if (console == coreLib || console == executing)
            throw new Exception("System.Console has the assembly of another type");
        if (console.GetName().Name != "System.Console")
            throw new Exception($"System.Console is in {console.GetName().Name}");
        Check(console, typeof(System.Console).Assembly);
        if (coreLib.GetName().Name != "System.Private.CoreLib")
            throw new Exception($"object is in {coreLib.GetName().Name}");
    }

    static void Check(Assembly expected, Assembly actual)
    {
        if (!ReferenceEquals(expected, actual))
            throw new Exception($"Expected {expected.FullName}, got {actual.FullName}");
    }
}

namespace TypeAssemblyNamespace.Inner
{
    class TypeInNamespace
    {
        public class Nested { }
    }
}
